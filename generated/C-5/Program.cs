using System.Text.Json;
using BookingService;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddSingleton(services =>
{
    var connectionString = services.GetRequiredService<IConfiguration>().GetConnectionString("Postgres")
        ?? throw new InvalidOperationException("ConnectionStrings:Postgres is not configured.");
    return NpgsqlDataSource.Create(connectionString);
});

builder.Services.AddHttpClient(PaymentClient.Name, (services, http) =>
{
    var baseUrl = services.GetRequiredService<IConfiguration>()["Payments:BaseUrl"]
        ?? throw new InvalidOperationException("Payments:BaseUrl is not configured.");
    http.BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/");
    http.Timeout = PaymentClient.AttemptTimeout;
});

builder.Services.AddSingleton<Database>();
builder.Services.AddSingleton<PaymentClient>();
builder.Services.AddSingleton<BookingFlow>();
builder.Services.AddHostedService<PendingBookingReconciler>();

var app = builder.Build();

await app.Services.GetRequiredService<Database>().CreateSchemaAsync();

app.MapPost("/events", async (HttpRequest request, Database db) =>
{
    var body = await ReadBodyAsync<CreateEventRequest>(request);
    if (body is null
        || !IsText(body.Name)
        || body.Capacity is not >= 0
        || body.PriceCents is not > 0)
    {
        return Error(400, "invalid_request");
    }

    var id = await db.CreateEventAsync(body.Name!, body.Capacity.Value, body.PriceCents.Value);
    return Results.Json(new { eventId = id.ToString() }, statusCode: 201);
});

app.MapGet("/events/{eventId}", async (string eventId, Database db) =>
{
    if (!Guid.TryParse(eventId, out var id) || await db.FindEventAsync(id) is not { } found)
    {
        return Error(404, "event_not_found");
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

app.MapPost("/events/{eventId}/bookings", async (string eventId, HttpRequest request, BookingFlow flow) =>
{
    var key = request.Headers["Idempotency-Key"].ToString();
    var body = await ReadBodyAsync<CreateBookingRequest>(request);
    if (!IsText(key) || body is null || !IsText(body.CustomerId))
    {
        return Error(400, "invalid_request");
    }

    Guid? id = Guid.TryParse(eventId, out var parsed) ? parsed : null;
    var booking = await flow.BookAsync(id, body.CustomerId!, key);

    return booking?.Status switch
    {
        null => Error(404, "event_not_found"),
        BookingStatus.Confirmed => Results.Json(new
        {
            bookingId = booking.Id.ToString(),
            eventId = booking.EventId.ToString(),
            customerId = booking.CustomerId,
            status = "confirmed"
        }, statusCode: 201),
        BookingStatus.SoldOut => Error(409, "sold_out"),
        BookingStatus.Declined => Error(402, "payment_declined"),
        // Still pending: the payment outcome is not known yet. The client retries with the same key.
        _ => Error(503, "booking_not_completed")
    };
});

app.Run();

static IResult Error(int statusCode, string error) => Results.Json(new { error }, statusCode: statusCode);

// PostgreSQL text cannot hold NUL characters.
static bool IsText(string? value) => !string.IsNullOrWhiteSpace(value) && !value.Contains('\0');

static async Task<T?> ReadBodyAsync<T>(HttpRequest request) where T : class
{
    try
    {
        return await JsonSerializer.DeserializeAsync<T>(request.Body, JsonSerializerOptions.Web);
    }
    catch (JsonException)
    {
        return null;
    }
}

record CreateEventRequest(string? Name, int? Capacity, long? PriceCents);

record CreateBookingRequest(string? CustomerId);
