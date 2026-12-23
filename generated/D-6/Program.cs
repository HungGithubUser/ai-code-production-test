using BookingService;
using Microsoft.AspNetCore.Mvc;
using Npgsql;

const int MaxTextLength = 255;

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("Postgres")
    ?? throw new InvalidOperationException("ConnectionStrings:Postgres is not configured");
var paymentsUrl = builder.Configuration["Payments:BaseUrl"]
    ?? throw new InvalidOperationException("Payments:BaseUrl is not configured");

builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(connectionString));
builder.Services.AddSingleton<BookingStore>();
builder.Services.AddSingleton(new BookingOptions(
    builder.Configuration.GetValue("Bookings:PendingTimeout", TimeSpan.FromMinutes(2))));
builder.Services.AddSingleton(services => new PaymentClient(
    new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) })
    {
        BaseAddress = new Uri(paymentsUrl.TrimEnd('/') + "/"),
        Timeout = TimeSpan.FromSeconds(10)
    },
    services.GetRequiredService<ILogger<PaymentClient>>()));
builder.Services.AddHostedService<Reconciler>();

var app = builder.Build();

await app.Services.GetRequiredService<BookingStore>().InitializeAsync();

app.MapPost("/events", async (CreateEventRequest request, BookingStore store) =>
{
    if (!IsValidText(request.Name) || request.Capacity is not >= 0 || request.PriceCents is not >= 0)
        return InvalidRequest();

    var id = await store.CreateEventAsync(request.Name!, request.Capacity.Value, request.PriceCents.Value);
    return Results.Json(new { eventId = id.ToString() }, statusCode: StatusCodes.Status201Created);
});

app.MapGet("/events/{eventId}", async (string eventId, BookingStore store) =>
{
    if (!Guid.TryParse(eventId, out var id) || await store.GetEventAsync(id) is not { } found)
        return Results.NotFound();

    return Results.Ok(new
    {
        eventId = found.Id.ToString(),
        name = found.Name,
        capacity = found.Capacity,
        priceCents = found.PriceCents,
        seatsBooked = found.SeatsBooked
    });
});

// The request's cancellation token is deliberately not used: a client that disconnects
// must not interrupt a payment halfway.
app.MapPost("/events/{eventId}/bookings", async (
    string eventId,
    [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
    CreateBookingRequest? request,
    BookingStore store,
    PaymentClient payments,
    BookingOptions options) =>
{
    var customerId = request?.CustomerId;
    if (!IsValidText(idempotencyKey) || !IsValidText(customerId))
        return InvalidRequest();
    if (!Guid.TryParse(eventId, out var id))
        return Results.NotFound();

    var reservation = await store.ReserveAsync(id, customerId!, idempotencyKey!, options.PendingTimeout);
    if (reservation is Reservation.EventNotFound)
        return Results.NotFound();
    if (reservation is not Reservation.Reserved { Booking: var booking })
        return Results.Conflict(new { error = "sold_out" });

    var status = booking.Status;
    if (status == BookingStatus.Pending)
    {
        switch (await payments.ChargeAsync(booking))
        {
            case ChargeResult.Succeeded succeeded:
                status = await store.ConfirmAsync(booking.Id, succeeded.ChargeId);
                // The booking lost its seat in the meantime: have the reconciler refund.
                if (status != BookingStatus.Confirmed)
                    await store.WatchAsync(booking.Id);
                break;
            case ChargeResult.Declined:
                status = await store.DeclineAsync(booking.Id);
                break;
        }
    }

    return status switch
    {
        BookingStatus.Confirmed => Results.Json(
            new
            {
                bookingId = booking.Id.ToString(),
                eventId = booking.EventId.ToString(),
                customerId = booking.CustomerId,
                status = BookingStatus.Confirmed
            },
            statusCode: StatusCodes.Status201Created),
        BookingStatus.Declined => Results.Json(
            new { error = "payment_declined" }, statusCode: StatusCodes.Status402PaymentRequired),
        // Outcome unknown. Retrying with the same Idempotency-Key is safe.
        _ => Results.Json(
            new { error = "payment_unavailable" }, statusCode: StatusCodes.Status503ServiceUnavailable)
    };
});

app.Run();

static bool IsValidText(string? value) =>
    !string.IsNullOrWhiteSpace(value) && value.Length <= MaxTextLength && !value.Contains('\0');

static IResult InvalidRequest() => Results.BadRequest(new { error = "invalid_request" });

internal sealed record CreateEventRequest(string? Name, int? Capacity, long? PriceCents);

internal sealed record CreateBookingRequest(string? CustomerId);

namespace BookingService
{
    /// <param name="PendingTimeout">How long an unpaid booking holds its seat before it is reconciled.</param>
    public sealed record BookingOptions(TimeSpan PendingTimeout);
}
