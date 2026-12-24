using System.Text.Json;
using BookingService;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("Postgres")
    ?? throw new InvalidOperationException("ConnectionStrings:Postgres is not configured.");
var paymentsUrl = builder.Configuration["Payments:BaseUrl"]
    ?? throw new InvalidOperationException("Payments:BaseUrl is not configured.");

builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(connectionString));
builder.Services.AddHttpClient(PaymentClient.Name, client =>
{
    client.BaseAddress = new Uri(paymentsUrl.TrimEnd('/') + "/");
    // Must stay well below BookingStore.LeaseSeconds.
    client.Timeout = TimeSpan.FromSeconds(10);
});
builder.Services.AddSingleton<PaymentClient>();
builder.Services.AddSingleton<BookingStore>();
builder.Services.AddSingleton<BookingProcessor>();
builder.Services.AddHostedService<RecoveryWorker>();

var app = builder.Build();

await app.Services.GetRequiredService<BookingStore>().CreateSchemaAsync();

app.MapPost("/events", async (CreateEvent body, BookingStore store) =>
{
    if (string.IsNullOrWhiteSpace(body.Name) || body.Name.Contains('\0')
        || body.Capacity is not >= 0 || body.PriceCents is not > 0)
    {
        return Results.Json(new { error = "invalid_request" }, statusCode: 400);
    }

    var eventId = await store.CreateEventAsync(body.Name, body.Capacity.Value, body.PriceCents.Value);
    return Results.Json(new { eventId }, statusCode: 201);
});

app.MapGet("/events/{eventId}", async (string eventId, BookingStore store) =>
    await store.FindEventAsync(eventId) is { } found
        ? Results.Ok(found)
        : Results.Json(new { error = "event_not_found" }, statusCode: 404));

app.MapPost("/events/{eventId}/bookings", async (
    string eventId, HttpRequest request, BookingStore store, BookingProcessor processor) =>
{
    var key = request.Headers["Idempotency-Key"].ToString();
    if (string.IsNullOrWhiteSpace(key) || key.Length > 1000)
    {
        return Results.Json(new { error = "invalid_request" }, statusCode: 400);
    }

    // A known key always gets the result of its first request, whatever this request contains.
    var booking = await store.FindByKeyAsync(key)
        ?? await store.CreateBookingAsync(key, eventId, await ReadCustomerIdAsync(request));

    if (booking.Status == BookingStatus.Pending)
    {
        // Returns false if another request or instance is working on this booking right now.
        await processor.TryProcessAsync(booking.Id);
        booking = await store.FindByKeyAsync(key) ?? booking;
    }

    return booking.Status switch
    {
        BookingStatus.Confirmed => Results.Json(
            new { bookingId = booking.Id.ToString("N"), eventId = booking.EventId, customerId = booking.CustomerId, status = "confirmed" },
            statusCode: 201),
        BookingStatus.Declined => Results.Json(new { error = "payment_declined" }, statusCode: 402),
        BookingStatus.SoldOut => Results.Json(new { error = "sold_out" }, statusCode: 409),
        BookingStatus.EventNotFound => Results.Json(new { error = "event_not_found" }, statusCode: 404),
        BookingStatus.Invalid => Results.Json(new { error = "invalid_request" }, statusCode: 400),
        _ => Results.Json(new { error = "booking_incomplete" }, statusCode: 503),
    };
});

app.Run();

static async Task<string?> ReadCustomerIdAsync(HttpRequest request)
{
    try
    {
        using var body = await JsonDocument.ParseAsync(request.Body);
        if (body.RootElement.ValueKind == JsonValueKind.Object
            && body.RootElement.TryGetProperty("customerId", out var property)
            && property.ValueKind == JsonValueKind.String)
        {
            var customerId = property.GetString();
            return string.IsNullOrWhiteSpace(customerId) || customerId.Contains('\0') ? null : customerId;
        }
    }
    catch (JsonException)
    {
        // Malformed JSON is the same as a missing customerId.
    }

    return null;
}

record CreateEvent(string? Name, int? Capacity, long? PriceCents);
