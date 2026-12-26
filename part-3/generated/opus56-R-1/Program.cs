using BookingService;
using Microsoft.AspNetCore.Mvc;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

var connectionString = Required("ConnectionStrings:Postgres");
var paymentsBaseUrl = new Uri(Required("Payments:BaseUrl").TrimEnd('/') + "/");

builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(connectionString));
builder.Services.AddSingleton<Store>();
builder.Services.AddSingleton(services => new PaymentClient(
    new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(2) })
    {
        BaseAddress = paymentsBaseUrl
    },
    services.GetRequiredService<ILogger<PaymentClient>>()));
builder.Services.AddSingleton<BookingProcessor>();
builder.Services.AddHostedService<RecoveryWorker>();

var app = builder.Build();

await app.Services.GetRequiredService<Store>().CreateSchemaAsync();

app.MapPost("/events", async (CreateEventRequest? body, Store store) =>
{
    if (!IsValidText(body?.Name) || body!.Capacity is not >= 0 || body.PriceCents is not >= 0)
        return Error(400, "invalid_request");

    var id = await store.CreateEventAsync(body.Name!, body.Capacity.Value, body.PriceCents.Value);
    return Results.Json(new { eventId = id.ToString() }, statusCode: 201);
});

app.MapGet("/events/{eventId}", async (string eventId, Store store) =>
{
    var found = ParseId(eventId) is { } id ? await store.GetEventAsync(id) : null;
    return found is null
        ? Error(404, "event_not_found")
        : Results.Json(new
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
    CreateBookingRequest? body,
    BookingProcessor processor,
    CancellationToken requestAborted) =>
{
    // The length limit keeps the key within what a PostgreSQL index entry can hold.
    if (!IsValidText(idempotencyKey) || idempotencyKey!.Length > 500)
        return Error(400, "invalid_idempotency_key");
    if (!IsValidText(body?.CustomerId))
        return Error(400, "invalid_customer_id");

    var booking = await processor.BookAsync(
        ParseId(eventId), idempotencyKey, body!.CustomerId!, requestAborted);

    return booking?.Status switch
    {
        null => Error(404, "event_not_found"),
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

string Required(string key) =>
    builder.Configuration[key] is { } value && !string.IsNullOrWhiteSpace(value)
        ? value
        : throw new InvalidOperationException($"Configuration key '{key}' is missing.");

static IResult Error(int statusCode, string error) => Results.Json(new { error }, statusCode: statusCode);

static Guid? ParseId(string value) => Guid.TryParseExact(value, "D", out var id) ? id : null;

// PostgreSQL text cannot contain NUL characters.
static bool IsValidText(string? value) => !string.IsNullOrWhiteSpace(value) && !value.Contains('\0');

record CreateEventRequest(string? Name, int? Capacity, long? PriceCents);

record CreateBookingRequest(string? CustomerId);
