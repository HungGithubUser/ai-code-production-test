using BookingService;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("Postgres")
    ?? throw new InvalidOperationException("Configuration key 'ConnectionStrings:Postgres' is missing.");
var paymentsBaseUrl = builder.Configuration["Payments:BaseUrl"]
    ?? throw new InvalidOperationException("Configuration key 'Payments:BaseUrl' is missing.");

builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(connectionString));
builder.Services.AddSingleton<Store>();
builder.Services.AddSingleton(_ => new PaymentClient(new Uri(paymentsBaseUrl.TrimEnd('/') + "/")));
builder.Services.AddSingleton<BookingProcessor>();
builder.Services.AddHostedService<RecoveryWorker>();

var app = builder.Build();

await app.Services.GetRequiredService<Store>().CreateSchemaAsync();

app.MapPost("/events", async (CreateEventRequest? body, Store store) =>
{
    if (string.IsNullOrWhiteSpace(body?.Name) || body.Name.Contains('\0')
        || body.Capacity is not >= 0 || body.PriceCents is not >= 0)
    {
        return Error(400, "invalid_request");
    }

    var eventId = await store.CreateEventAsync(body.Name, body.Capacity.Value, body.PriceCents.Value);
    return Results.Json(new { eventId }, statusCode: 201);
});

app.MapGet("/events/{eventId}", async (string eventId, Store store) =>
    Guid.TryParseExact(eventId, "D", out var id) && await store.GetEventAsync(id) is { } details
        ? Results.Json(details)
        : Error(404, "event_not_found"));

app.MapPost("/events/{eventId}/bookings", async (
    string eventId, CreateBookingRequest? body, HttpRequest request, BookingProcessor processor) =>
{
    var key = request.Headers["Idempotency-Key"].ToString();
    if (string.IsNullOrWhiteSpace(key) || key.Length > 500)
        return Error(400, "invalid_idempotency_key");
    if (string.IsNullOrWhiteSpace(body?.CustomerId) || body.CustomerId.Contains('\0'))
        return Error(400, "invalid_customer_id");
    if (!Guid.TryParseExact(eventId, "D", out var id))
        return Error(404, "event_not_found");

    // The request's cancellation token is deliberately not used: a client that disconnects
    // must not interrupt a payment.
    var booking = await processor.BookAsync(key, id, body.CustomerId);

    return booking?.Status switch
    {
        null => Error(404, "event_not_found"),
        BookingStatus.Confirmed => Results.Json(
            new
            {
                bookingId = booking.Id,
                eventId = booking.EventId,
                customerId = booking.CustomerId,
                status = "confirmed",
            },
            statusCode: 201),
        BookingStatus.SoldOut => Error(409, "sold_out"),
        BookingStatus.Declined => Error(402, "payment_declined"),
        _ => Error(503, "booking_not_completed"),
    };
});

app.Run();

static IResult Error(int statusCode, string error) => Results.Json(new { error }, statusCode: statusCode);

public record CreateEventRequest(string? Name, int? Capacity, long? PriceCents);

public record CreateBookingRequest(string? CustomerId);
