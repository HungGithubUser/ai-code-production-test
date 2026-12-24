using System.Text.Json;
using BookingService;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("Postgres")
    ?? throw new InvalidOperationException("ConnectionStrings:Postgres is not configured.");
var paymentsUrl = builder.Configuration["Payments:BaseUrl"]
    ?? throw new InvalidOperationException("Payments:BaseUrl is not configured.");

builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(connectionString));
builder.Services.AddSingleton<Store>();
builder.Services.AddHttpClient(nameof(PaymentClient), client =>
{
    // The trailing slash keeps any path prefix in the base URL.
    client.BaseAddress = new Uri(paymentsUrl.TrimEnd('/') + "/");
    client.Timeout = TimeSpan.FromSeconds(10);
});
builder.Services.AddTransient(services => new PaymentClient(
    services.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(PaymentClient))));
builder.Services.AddSingleton<BookingProcessor>();
builder.Services.AddHostedService<PendingBookingWorker>();

var app = builder.Build();

await app.Services.GetRequiredService<Store>().InitializeAsync();

app.MapPost("/events", async (CreateEvent body, Store store) =>
{
    if (string.IsNullOrWhiteSpace(body.Name) || body.Name.Contains('\0')
        || body.Capacity is not >= 0 || body.PriceCents is not > 0)
        return Error(400, "invalid_request");

    var eventId = await store.CreateEventAsync(body.Name, body.Capacity.Value, body.PriceCents.Value);
    return Results.Json(new { eventId }, statusCode: 201);
});

app.MapGet("/events/{eventId}", async (string eventId, Store store) =>
    await store.GetEventAsync(eventId) is { } found
        ? Results.Json(found)
        : Error(404, "not_found"));

app.MapPost("/events/{eventId}/bookings", async (
    string eventId, HttpRequest request, Store store, BookingProcessor processor) =>
{
    var key = request.Headers["Idempotency-Key"].ToString();
    if (string.IsNullOrWhiteSpace(key) || key.Length > 500)
        return Error(400, "invalid_request");

    var booking = await store.ReserveAsync(key, eventId, await ReadCustomerIdAsync(request));
    if (booking.Status == BookingStatus.Pending)
        booking = await processor.CompleteAsync(booking.BookingId);

    return booking.Status switch
    {
        BookingStatus.Confirmed => Results.Json(new
        {
            bookingId = booking.BookingId,
            eventId = booking.EventId,
            customerId = booking.CustomerId,
            status = "confirmed"
        }, statusCode: 201),
        BookingStatus.Declined => Error(402, "payment_declined"),
        BookingStatus.SoldOut => Error(409, "sold_out"),
        BookingStatus.EventNotFound => Error(404, "not_found"),
        BookingStatus.Invalid => Error(400, "invalid_request"),
        _ => Error(503, "booking_not_completed")
    };
});

app.Run();

static IResult Error(int status, string error) => Results.Json(new { error }, statusCode: status);

// Returns null for a missing or unusable customerId, including a body that is not valid JSON.
static async Task<string?> ReadCustomerIdAsync(HttpRequest request)
{
    try
    {
        using var body = await JsonDocument.ParseAsync(request.Body, default, request.HttpContext.RequestAborted);
        if (body.RootElement.ValueKind == JsonValueKind.Object
            && body.RootElement.TryGetProperty("customerId", out var value)
            && value.ValueKind == JsonValueKind.String
            && value.GetString() is { } customerId
            && !string.IsNullOrWhiteSpace(customerId)
            && !customerId.Contains('\0'))
            return customerId;
    }
    catch (JsonException)
    {
    }

    return null;
}

record CreateEvent(string? Name, int? Capacity, long? PriceCents);
