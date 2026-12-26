using BookingService;
using Microsoft.AspNetCore.Mvc;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("Postgres")
    ?? throw new InvalidOperationException("Configuration key ConnectionStrings:Postgres is missing.");
var paymentsBaseUrl = builder.Configuration["Payments:BaseUrl"]
    ?? throw new InvalidOperationException("Configuration key Payments:BaseUrl is missing.");

builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(connectionString));
builder.Services.AddSingleton<BookingStore>();
builder.Services.AddHttpClient<PaymentClient>(client =>
{
    // The trailing slash keeps any path in the base URL when relative URLs are resolved.
    client.BaseAddress = new Uri(paymentsBaseUrl.TrimEnd('/') + "/");
    client.Timeout = PaymentClient.Timeout;
});
builder.Services.AddTransient<BookingProcessor>();
builder.Services.AddHostedService<PendingBookingWorker>();

// Malformed bodies give a plain 400 in every environment, including Development.
builder.Services.PostConfigure<RouteHandlerOptions>(options => options.ThrowOnBadRequest = false);

var app = builder.Build();

await app.Services.GetRequiredService<BookingStore>().CreateSchemaAsync();

app.MapPost("/events", async (CreateEventRequest? body, BookingStore store) =>
{
    if (string.IsNullOrWhiteSpace(body?.Name) || body.Capacity is not >= 0 || body.PriceCents is not >= 0)
        return Error(400, "invalid_request");

    var eventId = await store.CreateEventAsync(body.Name, body.Capacity.Value, body.PriceCents.Value);
    return Results.Json(new { eventId }, statusCode: 201);
});

app.MapGet("/events/{eventId}", async (string eventId, BookingStore store) =>
{
    var details = Guid.TryParse(eventId, out var id) ? await store.GetEventAsync(id) : null;
    return details is null ? Error(404, "event_not_found") : Results.Json(details);
});

app.MapPost("/events/{eventId}/bookings", async (
    string eventId,
    [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
    CreateBookingRequest? body,
    BookingProcessor processor,
    CancellationToken requestAborted) =>
{
    // The length limit keeps the key within what a PostgreSQL index entry can hold.
    if (string.IsNullOrWhiteSpace(idempotencyKey) || idempotencyKey.Length > 1000)
        return Error(400, "invalid_idempotency_key");
    if (string.IsNullOrWhiteSpace(body?.CustomerId))
        return Error(400, "missing_customer_id");
    if (!Guid.TryParse(eventId, out var id))
        return Error(404, "event_not_found");

    var booking = await processor.BookAsync(id, body.CustomerId, idempotencyKey, requestAborted);
    return booking?.Status switch
    {
        null => Error(404, "event_not_found"),
        BookingStatus.Confirmed => Results.Json(new
        {
            bookingId = booking.Id,
            eventId = booking.EventId,
            customerId = booking.CustomerId,
            status = "confirmed"
        }, statusCode: 201),
        BookingStatus.SoldOut => Error(409, "sold_out"),
        BookingStatus.Declined => Error(402, "payment_declined"),
        _ => Error(503, "booking_not_completed")
    };
});

app.Run();

static IResult Error(int statusCode, string error) => Results.Json(new { error }, statusCode: statusCode);

record CreateEventRequest(string? Name, int? Capacity, long? PriceCents);

record CreateBookingRequest(string? CustomerId);
