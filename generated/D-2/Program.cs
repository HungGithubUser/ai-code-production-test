using BookingService;
using Microsoft.AspNetCore.Mvc;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("Postgres")
    ?? throw new InvalidOperationException("ConnectionStrings:Postgres is not configured.");
var paymentsUrl = builder.Configuration["Payments:BaseUrl"]
    ?? throw new InvalidOperationException("Payments:BaseUrl is not configured.");

builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(connectionString));
builder.Services.AddSingleton<BookingStore>();
builder.Services.AddHttpClient<PaymentClient>(client =>
{
    // The trailing slash keeps any path in the base URL when relative paths are resolved.
    client.BaseAddress = new Uri(paymentsUrl.TrimEnd('/') + "/");
    client.Timeout = TimeSpan.FromSeconds(10);
})
// The reconciler keeps its client for the life of the process, so recycle connections to follow DNS changes.
.UseSocketsHttpHandler((handler, _) => handler.PooledConnectionLifetime = TimeSpan.FromMinutes(2));
builder.Services.AddHostedService<Reconciler>();

var app = builder.Build();

await app.Services.GetRequiredService<BookingStore>().InitializeAsync();

app.MapPost("/events", async (CreateEventRequest request, BookingStore store) =>
{
    if (!IsText(request.Name, 500) || request.Capacity is not >= 0 || request.PriceCents is not > 0)
        return Error(400, "invalid_request");

    var id = await store.CreateEventAsync(request.Name!, request.Capacity.Value, request.PriceCents.Value);
    return Results.Json(new { eventId = id.ToString() }, statusCode: 201);
});

app.MapGet("/events/{eventId}", async (string eventId, BookingStore store) =>
{
    if (!Guid.TryParse(eventId, out var id) || await store.GetEventAsync(id) is not { } e)
        return Error(404, "not_found");

    return Results.Ok(new
    {
        eventId = e.Id.ToString(),
        name = e.Name,
        capacity = e.Capacity,
        priceCents = e.PriceCents,
        seatsBooked = e.SeatsBooked,
    });
});

// The request's cancellation token is deliberately unused: a client that disconnects
// must not interrupt a payment halfway.
app.MapPost("/events/{eventId}/bookings", async (
    string eventId,
    [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
    BookingRequest request,
    BookingStore store,
    PaymentClient payments,
    ILogger<Program> logger) =>
{
    if (!IsText(idempotencyKey, 255) || !IsText(request.CustomerId, 255))
        return Error(400, "invalid_request");
    if (!Guid.TryParse(eventId, out var id))
        return Error(404, "not_found");

    var reservation = await store.ReserveAsync(id, request.CustomerId!, idempotencyKey!, Reconciler.PendingGrace);
    if (reservation.Outcome == ReserveOutcome.EventNotFound)
        return Error(404, "not_found");
    if (reservation.Outcome == ReserveOutcome.SoldOut)
        return Error(409, "sold_out");

    var booking = reservation.Booking!;
    if (booking.Status == BookingStatus.Confirmed)
        return Confirmed(booking);
    if (booking.Status == BookingStatus.Declined)
        return Error(402, "payment_declined");

    // Pending: either new, or an earlier attempt with this key that never got a definite answer.
    ChargeResult charge;
    try
    {
        charge = await payments.ChargeAsync(booking);
    }
    catch (PaymentUnavailableException e)
    {
        // The customer may have been charged, so the seat stays held until a retry or the reconciler knows.
        logger.LogWarning(e, "Payment outcome unknown for booking {BookingId}", booking.Id);
        return Error(503, "payment_unavailable");
    }

    switch (charge.Outcome)
    {
        case ChargeOutcome.Succeeded:
            return await store.ConfirmAsync(booking.Id, charge.ChargeId!)
                ? Confirmed(booking)
                : Error(503, "booking_not_completed");

        case ChargeOutcome.Declined:
            return await store.DeclineAsync(booking.Id) == BookingStatus.Confirmed
                ? Confirmed(booking)
                : Error(402, "payment_declined");

        default: // the charge for this booking has already been refunded
            await store.ExpireAsync(booking.Id);
            return Error(503, "booking_not_completed");
    }
});

app.Run();

static IResult Error(int status, string error) => Results.Json(new { error }, statusCode: status);

static IResult Confirmed(Booking booking) => Results.Json(
    new
    {
        bookingId = booking.Id.ToString(),
        eventId = booking.EventId.ToString(),
        customerId = booking.CustomerId,
        status = BookingStatus.Confirmed,
    },
    statusCode: 201);

// PostgreSQL text cannot hold NUL, and the length limit keeps index entries within bounds.
static bool IsText(string? value, int maxLength) =>
    !string.IsNullOrWhiteSpace(value) && value.Length <= maxLength && !value.Contains('\0');

record CreateEventRequest(string? Name, int? Capacity, int? PriceCents);

record BookingRequest(string? CustomerId);
