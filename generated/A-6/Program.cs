using System.Text.Json;
using BookingService;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("Postgres")
    ?? throw new InvalidOperationException("ConnectionStrings:Postgres is not configured.");
var paymentsBaseUrl = builder.Configuration["Payments:BaseUrl"]
    ?? throw new InvalidOperationException("Payments:BaseUrl is not configured.");

var connectionSettings = new NpgsqlConnectionStringBuilder(connectionString);
if (!connectionSettings.ContainsKey("Maximum Pool Size"))
{
    // Two instances share the database; PostgreSQL allows 100 connections by default.
    connectionSettings.MaxPoolSize = 40;
}

builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(connectionSettings.ConnectionString));
builder.Services.AddSingleton<Database>();
builder.Services.AddHttpClient<PaymentClient>(client =>
{
    client.BaseAddress = new Uri(paymentsBaseUrl.TrimEnd('/') + "/");
    // Must stay well below BookingProcessor.LeaseSeconds.
    client.Timeout = TimeSpan.FromSeconds(10);
});
builder.Services.AddTransient<BookingProcessor>();
builder.Services.AddHostedService<Reconciler>();

var app = builder.Build();

await app.Services.GetRequiredService<Database>().InitializeAsync();

app.MapPost("/events", async (HttpRequest request, Database db) =>
{
    using var body = await ReadJsonAsync(request);
    if (body is null
        || !TryGetText(body.RootElement, "name", out var name)
        || !body.RootElement.TryGetProperty("capacity", out var capacityJson)
        || capacityJson.ValueKind != JsonValueKind.Number
        || !capacityJson.TryGetInt32(out var capacity)
        || capacity < 0
        || !body.RootElement.TryGetProperty("priceCents", out var priceJson)
        || priceJson.ValueKind != JsonValueKind.Number
        || !priceJson.TryGetInt64(out var priceCents)
        || priceCents < 0)
    {
        return Error(400, "invalid_request");
    }

    var id = await db.CreateEventAsync(name, capacity, priceCents);
    return Results.Json(new { eventId = id.ToString() }, statusCode: 201);
});

app.MapGet("/events/{eventId}", async (string eventId, Database db) =>
{
    var found = Guid.TryParse(eventId, out var id) ? await db.GetEventAsync(id) : null;
    return found is null
        ? Error(404, "event_not_found")
        : Results.Json(new
        {
            eventId = found.Id.ToString(),
            name = found.Name,
            capacity = found.Capacity,
            priceCents = found.PriceCents,
            seatsBooked = found.SeatsBooked,
        });
});

app.MapPost("/events/{eventId}/bookings", async (string eventId, HttpRequest request, BookingProcessor processor) =>
{
    var key = request.Headers["Idempotency-Key"].ToString();
    if (string.IsNullOrWhiteSpace(key) || key.Length > 500)
    {
        return Error(400, "invalid_idempotency_key");
    }

    using var body = await ReadJsonAsync(request);
    if (body is null || !TryGetText(body.RootElement, "customerId", out var customerId))
    {
        return Error(400, "invalid_request");
    }

    // Deliberately not tied to RequestAborted: a payment in progress must be recorded
    // even when the client stops waiting.
    var booking = await processor.BookAsync(key, Guid.TryParse(eventId, out var id) ? id.ToString() : eventId, customerId);

    return booking?.Status switch
    {
        BookingStatus.Confirmed => Results.Json(new
        {
            bookingId = booking.Id.ToString(),
            eventId = booking.EventId,
            customerId = booking.CustomerId,
            status = "confirmed",
        }, statusCode: 201),
        BookingStatus.SoldOut => Error(409, "sold_out"),
        BookingStatus.Declined => Error(402, "payment_declined"),
        BookingStatus.EventNotFound => Error(404, "event_not_found"),
        _ => Error(503, "booking_incomplete"),
    };
});

app.Run();

static IResult Error(int status, string code) => Results.Json(new { error = code }, statusCode: status);

static async Task<JsonDocument?> ReadJsonAsync(HttpRequest request)
{
    try
    {
        var document = await JsonDocument.ParseAsync(request.Body, cancellationToken: request.HttpContext.RequestAborted);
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

static bool TryGetText(JsonElement json, string property, out string value)
{
    value = "";
    if (!json.TryGetProperty(property, out var element) || element.ValueKind != JsonValueKind.String)
    {
        return false;
    }

    try
    {
        value = element.GetString()!;
    }
    catch (InvalidOperationException) // unpaired surrogate escape
    {
        return false;
    }

    // PostgreSQL text cannot contain NUL.
    return !string.IsNullOrWhiteSpace(value) && !value.Contains('\0');
}
