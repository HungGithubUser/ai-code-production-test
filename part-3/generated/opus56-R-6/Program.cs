using BookingService;
using Npgsql;

const int MaxIdempotencyKeyLength = 500; // Keeps the key within PostgreSQL's index row limit.

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration["ConnectionStrings:Postgres"]
    ?? throw new InvalidOperationException("ConnectionStrings:Postgres is not configured.");
var paymentsBaseUrl = builder.Configuration["Payments:BaseUrl"]
    ?? throw new InvalidOperationException("Payments:BaseUrl is not configured.");

builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(connectionString));
builder.Services.AddSingleton<Store>();
builder.Services.AddSingleton(services =>
    new PaymentClient(paymentsBaseUrl, services.GetRequiredService<ILogger<PaymentClient>>()));
builder.Services.AddSingleton<BookingProcessor>();
builder.Services.AddHostedService<RecoveryWorker>();

var app = builder.Build();

await app.Services.GetRequiredService<Store>().CreateSchemaAsync();

app.MapPost("/events", async (CreateEventRequest? body, Store store) =>
{
    if (!IsValidText(body?.Name) || body?.Capacity is not >= 0 || body.PriceCents is not >= 0)
        return Error(400, "invalid_request");

    var eventId = await store.CreateEventAsync(body.Name!, body.Capacity.Value, body.PriceCents.Value);
    return Results.Created($"/events/{eventId}", new { eventId });
});

app.MapGet("/events/{eventId}", async (string eventId, Store store) =>
{
    var found = Guid.TryParse(eventId, out var id) ? await store.GetEventAsync(id) : null;
    return found is null ? Error(404, "event_not_found") : Results.Ok(found);
});

app.MapPost("/events/{eventId}/bookings", async (
    string eventId, CreateBookingRequest? body, HttpRequest request, BookingProcessor processor) =>
{
    var key = request.Headers["Idempotency-Key"].ToString();
    if (string.IsNullOrWhiteSpace(key) || key.Length > MaxIdempotencyKeyLength)
        return Error(400, "invalid_idempotency_key");
    if (!IsValidText(body?.CustomerId))
        return Error(400, "invalid_customer_id");
    if (!Guid.TryParse(eventId, out var id))
        return Error(404, "event_not_found");

    // Deliberately not tied to the request being aborted: a started payment is always followed through.
    var result = await processor.BookAsync(id, key, body!.CustomerId!);

    if (result.EventNotFound)
        return Error(404, "event_not_found");

    return result.Booking switch
    {
        { Status: BookingStatus.Confirmed } b => Results.Json(
            new { bookingId = b.Id, eventId = b.EventId, customerId = b.CustomerId, status = "confirmed" },
            statusCode: 201),
        { Status: BookingStatus.SoldOut } => Error(409, "sold_out"),
        { Status: BookingStatus.Declined } => Error(402, "payment_declined"),
        _ => Error(503, "booking_not_completed"),
    };
});

app.Run();

// PostgreSQL text cannot contain NUL characters.
static bool IsValidText(string? value) => !string.IsNullOrWhiteSpace(value) && !value.Contains('\0');

static IResult Error(int statusCode, string error) => Results.Json(new { error }, statusCode: statusCode);

record CreateEventRequest(string? Name, int? Capacity, long? PriceCents);

record CreateBookingRequest(string? CustomerId);
