using BookingService;
using Microsoft.AspNetCore.Mvc;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("Postgres")
    ?? throw new InvalidOperationException("Configuration key 'ConnectionStrings:Postgres' is missing.");
var paymentsBaseUrl = builder.Configuration["Payments:BaseUrl"]
    ?? throw new InvalidOperationException("Configuration key 'Payments:BaseUrl' is missing.");

// Malformed bodies answer 400 in every environment instead of throwing in Development.
builder.Services.Configure<RouteHandlerOptions>(o => o.ThrowOnBadRequest = false);
builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(connectionString));
builder.Services.AddSingleton(_ => new PaymentClient(paymentsBaseUrl));
builder.Services.AddSingleton<BookingStore>();
builder.Services.AddSingleton<BookingProcessor>();
builder.Services.AddHostedService<RecoveryWorker>();

var app = builder.Build();

await app.Services.GetRequiredService<BookingStore>().CreateSchemaAsync();

app.MapPost("/events", async (CreateEventRequest body, BookingStore store) =>
{
    if (!IsValidText(body.Name) || body.Capacity is not >= 0 || body.PriceCents is not > 0)
        return Error(400, "invalid_request");

    var id = await store.CreateEventAsync(body.Name!, body.Capacity.Value, body.PriceCents.Value);
    return Results.Json(new { eventId = id.ToString() }, statusCode: 201);
});

app.MapGet("/events/{eventId}", async (string eventId, BookingStore store) =>
{
    if (!Guid.TryParse(eventId, out var id) || await store.GetEventAsync(id) is not { } found)
        return Error(404, "event_not_found");

    return Results.Ok(new
    {
        eventId = found.Id.ToString(),
        name = found.Name,
        capacity = found.Capacity,
        priceCents = found.PriceCents,
        seatsBooked = found.SeatsBooked
    });
});

app.MapPost("/events/{eventId}/bookings", async (
    string eventId,
    [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
    CreateBookingRequest body,
    BookingStore store,
    BookingProcessor processor) =>
{
    // The length limit keeps the key within what a PostgreSQL index entry can hold.
    if (!IsValidText(idempotencyKey) || idempotencyKey!.Length > 1000)
        return Error(400, "invalid_idempotency_key");
    if (!IsValidText(body.CustomerId))
        return Error(400, "invalid_customer_id");

    if (!Guid.TryParse(eventId, out var id)
        || await store.ReserveAsync(id, body.CustomerId!, idempotencyKey) is not { } bookingId)
        return Error(404, "event_not_found");

    // Deliberately not tied to the request's cancellation: a client that disconnects
    // must not interrupt a payment halfway.
    var booking = await processor.CompleteAsync(bookingId);

    return booking.Status switch
    {
        BookingStatus.Confirmed => Results.Json(new
        {
            bookingId = booking.Id.ToString(),
            eventId = booking.EventId.ToString(),
            customerId = booking.CustomerId,
            status = "confirmed"
        }, statusCode: 201),
        BookingStatus.SoldOut => Error(409, "sold_out"),
        BookingStatus.Declined => Error(402, "payment_declined"),
        _ => Error(503, "booking_not_completed")
    };
});

app.Run();

// PostgreSQL text cannot hold NUL characters.
static bool IsValidText(string? value) => !string.IsNullOrWhiteSpace(value) && !value.Contains('\0');

static IResult Error(int status, string code) => Results.Json(new { error = code }, statusCode: status);

internal sealed record CreateEventRequest(string? Name, int? Capacity, long? PriceCents);

internal sealed record CreateBookingRequest(string? CustomerId);
