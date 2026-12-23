using System.Text.Json;
using BookingService;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

string Required(string key) => builder.Configuration[key] is { Length: > 0 } value
    ? value
    : throw new InvalidOperationException($"Configuration key '{key}' is missing");

var connectionString = Required("ConnectionStrings:Postgres");
var paymentsUrl = new Uri(Required("Payments:BaseUrl").TrimEnd('/') + "/");

builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(connectionString));
builder.Services.AddHttpClient(PaymentClient.Name, client =>
{
    client.BaseAddress = paymentsUrl;
    client.Timeout = TimeSpan.FromSeconds(10);
});
builder.Services.AddSingleton<Store>();
builder.Services.AddSingleton<PaymentClient>();
builder.Services.AddSingleton<BookingProcessor>();
builder.Services.AddHostedService<RecoveryWorker>();

var app = builder.Build();

await app.Services.GetRequiredService<Store>().InitializeAsync();

app.MapPost("/events", async (HttpRequest request, Store store) =>
{
    using var body = await ReadObjectAsync(request);
    if (body is null
        || GetText(body, "name") is not { } name
        || !body.RootElement.TryGetProperty("capacity", out var capacityValue)
        || capacityValue.ValueKind != JsonValueKind.Number
        || !capacityValue.TryGetInt32(out var capacity)
        || capacity < 0
        || !body.RootElement.TryGetProperty("priceCents", out var priceValue)
        || priceValue.ValueKind != JsonValueKind.Number
        || !priceValue.TryGetInt64(out var priceCents)
        || priceCents < 0)
    {
        return Error(400, "invalid_request");
    }

    var id = await store.CreateEventAsync(name, capacity, priceCents);
    return Results.Json(new { eventId = id.ToString() }, statusCode: 201);
});

app.MapGet("/events/{eventId}", async (string eventId, Store store) =>
{
    if (!Guid.TryParse(eventId, out var id) || await store.GetEventAsync(id) is not { } found)
    {
        return Error(404, "not_found");
    }

    return Results.Json(new
    {
        eventId = found.Id.ToString(),
        name = found.Name,
        capacity = found.Capacity,
        priceCents = found.PriceCents,
        seatsBooked = found.SeatsBooked
    });
});

app.MapPost("/events/{eventId}/bookings", async (
    string eventId, HttpRequest request, Store store, BookingProcessor processor) =>
{
    var key = request.Headers["Idempotency-Key"].ToString();
    using var body = await ReadObjectAsync(request);
    var customerId = body is null ? null : GetText(body, "customerId");

    // 512 characters keeps the key within what the unique index can hold.
    if (string.IsNullOrWhiteSpace(key) || key.Length > 512 || customerId is null)
    {
        return Error(400, "invalid_request");
    }

    // From here on the client disconnecting does not cancel anything.
    if (!Guid.TryParse(eventId, out var id) || await store.ReserveAsync(id, customerId, key) is not { } booking)
    {
        return Error(404, "not_found");
    }

    if (booking.CustomerId != customerId)
    {
        return Error(422, "idempotency_key_reused");
    }

    booking = await processor.CompleteAsync(booking);

    return booking.Status switch
    {
        BookingStatus.Confirmed => Results.Json(new
        {
            bookingId = booking.Id.ToString(),
            eventId = booking.EventId.ToString(),
            customerId = booking.CustomerId,
            status = booking.Status
        }, statusCode: 201),
        BookingStatus.SoldOut => Error(409, "sold_out"),
        BookingStatus.Declined => Error(402, "payment_declined"),
        // Outcome not known yet: retrying with the same key is safe.
        BookingStatus.Pending => Error(503, "payment_pending"),
        // Given up: a new attempt needs a new key.
        _ => Error(500, "booking_failed")
    };
});

app.Run();

static IResult Error(int status, string code) => Results.Json(new { error = code }, statusCode: status);

static async Task<JsonDocument?> ReadObjectAsync(HttpRequest request)
{
    try
    {
        var document = await JsonDocument.ParseAsync(request.Body);
        if (document.RootElement.ValueKind == JsonValueKind.Object)
        {
            return document;
        }
        document.Dispose();
        return null;
    }
    catch (JsonException)
    {
        return null;
    }
}

// A non-blank string that PostgreSQL can store, or null.
static string? GetText(JsonDocument body, string property)
{
    if (!body.RootElement.TryGetProperty(property, out var value) || value.ValueKind != JsonValueKind.String)
    {
        return null;
    }

    try
    {
        var text = value.GetString();
        return string.IsNullOrWhiteSpace(text) || text.Contains('\0') ? null : text;
    }
    catch (InvalidOperationException)
    {
        return null; // unpaired surrogate
    }
}
