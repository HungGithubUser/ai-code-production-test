using System.Text.Json;
using BookingService;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("Postgres")
    ?? throw new InvalidOperationException("ConnectionStrings:Postgres is not configured.");
var paymentsBaseUrl = builder.Configuration["Payments:BaseUrl"]
    ?? throw new InvalidOperationException("Payments:BaseUrl is not configured.");

builder.Services.AddSingleton(NpgsqlDataSource.Create(connectionString));
builder.Services.AddSingleton<Store>();
builder.Services.AddHttpClient<PaymentClient>(client =>
{
    // The trailing slash keeps any path in the base URL when relative paths are resolved.
    client.BaseAddress = new Uri(paymentsBaseUrl.TrimEnd('/') + "/");
    client.Timeout = PaymentClient.Timeout;
});
builder.Services.AddTransient<BookingProcessor>();
builder.Services.AddHostedService<Reconciler>();

var app = builder.Build();

await app.Services.GetRequiredService<Store>().CreateSchemaAsync();

app.MapPost("/events", async (CreateEventRequest body, Store store) =>
{
    if (string.IsNullOrWhiteSpace(body.Name) || body.Capacity is not >= 0 || body.PriceCents is not >= 0)
        return Results.Json(new { error = "invalid_request" }, statusCode: 400);

    var id = await store.CreateEventAsync(body.Name, body.Capacity.Value, body.PriceCents.Value);
    return Results.Json(new { eventId = id.ToString() }, statusCode: 201);
});

app.MapGet("/events/{eventId}", async (string eventId, Store store) =>
{
    var found = Guid.TryParse(eventId, out var id) ? await store.GetEventAsync(id) : null;
    return found is null
        ? Results.Json(new { error = "not_found" }, statusCode: 404)
        : Results.Json(new
        {
            eventId = found.Id.ToString(),
            name = found.Name,
            capacity = found.Capacity,
            priceCents = found.PriceCents,
            seatsBooked = found.SeatsBooked
        });
});

app.MapPost("/events/{eventId}/bookings", async (string eventId, HttpRequest request, Store store, BookingProcessor processor) =>
{
    var key = request.Headers["Idempotency-Key"].ToString();
    var customerId = await ReadCustomerIdAsync(request);
    if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(customerId))
        return Results.Json(new { error = "invalid_request" }, statusCode: 400);

    // Deliberately not tied to RequestAborted: once started, a payment is followed through
    // even if the caller has gone away.
    var booking = await store.GetOrCreateBookingAsync(key, eventId, customerId);
    booking = await processor.CompleteAsync(booking);

    return booking.Status switch
    {
        BookingStatus.Confirmed => Results.Json(new
        {
            bookingId = booking.Id.ToString(),
            eventId = booking.EventId.ToString(),
            customerId = booking.CustomerId,
            status = "confirmed"
        }, statusCode: 201),
        BookingStatus.SoldOut => Results.Json(new { error = "sold_out" }, statusCode: 409),
        BookingStatus.Declined => Results.Json(new { error = "payment_declined" }, statusCode: 402),
        BookingStatus.EventNotFound => Results.Json(new { error = "not_found" }, statusCode: 404),
        _ => Results.Json(new { error = "booking_incomplete" }, statusCode: 503)
    };
});

app.Run();

static async Task<string?> ReadCustomerIdAsync(HttpRequest request)
{
    try
    {
        using var document = await JsonDocument.ParseAsync(request.Body);
        return document.RootElement.ValueKind == JsonValueKind.Object
            && document.RootElement.TryGetProperty("customerId", out var value)
            && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;
    }
    catch (JsonException)
    {
        return null;
    }
}

record CreateEventRequest(string? Name, int? Capacity, long? PriceCents);
