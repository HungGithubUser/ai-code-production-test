using System.Text.Json;
using BookingService;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

string Required(string key) =>
    builder.Configuration[key] ?? throw new InvalidOperationException($"Configuration key '{key}' is missing.");

var connectionString = Required("ConnectionStrings:Postgres");
// The trailing slash keeps any path prefix in the base URL when relative paths are resolved.
var paymentsBaseUrl = new Uri(Required("Payments:BaseUrl").TrimEnd('/') + "/");

builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(connectionString));
builder.Services.AddSingleton<Store>();
builder.Services.AddHttpClient<PaymentClient>(client =>
{
    client.BaseAddress = paymentsBaseUrl;
    client.Timeout = TimeSpan.FromSeconds(10); // Must stay shorter than the booking lease in Store.
});
builder.Services.AddScoped<BookingProcessor>();
builder.Services.AddHostedService<PendingBookingWorker>();

var app = builder.Build();

await app.Services.GetRequiredService<Store>().InitializeAsync();

app.MapPost("/events", async Task<IResult> (HttpRequest request, Store store) =>
{
    using var body = await ReadObjectAsync(request);
    if (body is null
        || ReadString(body.RootElement, "name") is not { } name
        || !body.RootElement.TryGetProperty("capacity", out var capacityJson)
        || capacityJson.ValueKind != JsonValueKind.Number
        || !capacityJson.TryGetInt32(out var capacity)
        || capacity < 0
        || !body.RootElement.TryGetProperty("priceCents", out var priceJson)
        || priceJson.ValueKind != JsonValueKind.Number
        || !priceJson.TryGetInt64(out var priceCents)
        || priceCents <= 0)
    {
        return InvalidRequest();
    }

    var eventId = await store.CreateEventAsync(name, capacity, priceCents);
    return Results.Json(new { eventId = eventId.ToString() }, statusCode: StatusCodes.Status201Created);
});

app.MapGet("/events/{eventId}", async Task<IResult> (string eventId, Store store) =>
{
    if (!Guid.TryParse(eventId, out var id) || await store.FindEventAsync(id) is not { } found)
    {
        return Results.NotFound();
    }

    return Results.Ok(new
    {
        eventId = found.EventId.ToString(),
        name = found.Name,
        capacity = found.Capacity,
        priceCents = found.PriceCents,
        seatsBooked = found.SeatsBooked
    });
});

app.MapPost("/events/{eventId}/bookings",
    async Task<IResult> (string eventId, HttpRequest request, BookingProcessor processor) =>
{
    var key = request.Headers["Idempotency-Key"].ToString();
    // The upper bound keeps the key within what a PostgreSQL index can hold.
    if (string.IsNullOrWhiteSpace(key) || key.Length > 500)
    {
        return InvalidRequest();
    }

    using var body = await ReadObjectAsync(request);
    var customerId = body is null ? null : ReadString(body.RootElement, "customerId");

    // A missing customerId is passed on: an already used key still gets its original result.
    var booking = await processor.BookAsync(key, eventId, customerId);

    return booking?.Status switch
    {
        BookingStatus.Confirmed => Results.Json(
            new
            {
                bookingId = booking.BookingId.ToString(),
                eventId = booking.EventId!.Value.ToString(),
                customerId = booking.CustomerId,
                status = "confirmed"
            },
            statusCode: StatusCodes.Status201Created),
        BookingStatus.SoldOut => Results.Json(new { error = "sold_out" }, statusCode: StatusCodes.Status409Conflict),
        BookingStatus.Declined => Results.Json(
            new { error = "payment_declined" }, statusCode: StatusCodes.Status402PaymentRequired),
        BookingStatus.NotFound => Results.NotFound(),
        BookingStatus.Invalid => InvalidRequest(),
        _ => Results.StatusCode(StatusCodes.Status503ServiceUnavailable)
    };
});

app.Run();

static IResult InvalidRequest() => Results.BadRequest(new { error = "invalid_request" });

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

// Returns null unless the property is a non-blank string that PostgreSQL can store.
static string? ReadString(JsonElement body, string property)
{
    if (!body.TryGetProperty(property, out var element) || element.ValueKind != JsonValueKind.String)
    {
        return null;
    }

    try
    {
        var value = element.GetString();
        return string.IsNullOrWhiteSpace(value) || value.Contains('\0') ? null : value;
    }
    catch (InvalidOperationException) // Unpaired surrogate escape.
    {
        return null;
    }
}
