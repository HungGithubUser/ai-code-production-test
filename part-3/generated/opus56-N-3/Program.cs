using BookingService;
using Npgsql;

const int MaxIdempotencyKeyLength = 500; // keeps the key within PostgreSQL's index entry size

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("Postgres")
    ?? throw new InvalidOperationException("Configuration key 'ConnectionStrings:Postgres' is missing.");
var paymentsBaseUrl = builder.Configuration["Payments:BaseUrl"]
    ?? throw new InvalidOperationException("Configuration key 'Payments:BaseUrl' is missing.");

builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(connectionString));
builder.Services.AddSingleton(_ => new HttpClient(new SocketsHttpHandler
{
    PooledConnectionLifetime = TimeSpan.FromMinutes(2),
    AllowAutoRedirect = false,
})
{
    BaseAddress = new Uri(paymentsBaseUrl.TrimEnd('/') + "/"),
    Timeout = PaymentClient.Timeout,
});
builder.Services.AddSingleton<PaymentClient>();
builder.Services.AddSingleton<Database>();
builder.Services.AddSingleton<BookingProcessor>();
builder.Services.AddHostedService<RecoveryWorker>();

var app = builder.Build();

await app.Services.GetRequiredService<Database>().CreateSchemaAsync();

app.MapPost("/events", async (CreateEventRequest? body, Database db) =>
{
    if (!IsValidText(body?.Name)
        || body?.Capacity is not { } capacity || capacity < 0
        || body.PriceCents is not { } priceCents || priceCents < 1)
    {
        return Error(400, "invalid_request");
    }

    var eventId = await db.CreateEventAsync(body.Name!, capacity, priceCents);
    return Results.Created($"/events/{eventId}", new { eventId });
});

app.MapGet("/events/{eventId}", async (string eventId, Database db) =>
    Guid.TryParse(eventId, out var id) && await db.GetEventAsync(id) is { } found
        ? Results.Ok(found)
        : Error(404, "event_not_found"));

app.MapPost("/events/{eventId}/bookings", async (
    string eventId, CreateBookingRequest? body, HttpRequest request, BookingProcessor processor) =>
{
    var idempotencyKey = request.Headers["Idempotency-Key"].ToString();
    if (!IsValidText(idempotencyKey) || idempotencyKey.Length > MaxIdempotencyKeyLength
        || !IsValidText(body?.CustomerId))
    {
        return Error(400, "invalid_request");
    }

    if (!Guid.TryParse(eventId, out var id))
    {
        return Error(404, "event_not_found");
    }

    var booking = await processor.BookAsync(id, body!.CustomerId!, idempotencyKey, request.HttpContext.RequestAborted);
    return booking switch
    {
        null => Error(404, "event_not_found"),
        { Status: BookingStatus.Confirmed } => Results.Json(new
        {
            bookingId = booking.Id,
            eventId = booking.EventId,
            customerId = booking.CustomerId,
            status = booking.Status,
        }, statusCode: 201),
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
