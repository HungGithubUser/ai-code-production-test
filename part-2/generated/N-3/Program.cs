using System.Text.Json;
using BookingService;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("Postgres")
    ?? throw new InvalidOperationException("ConnectionStrings:Postgres is not configured.");
var paymentsUrl = builder.Configuration["Payments:BaseUrl"]
    ?? throw new InvalidOperationException("Payments:BaseUrl is not configured.");

builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(connectionString));
builder.Services.AddHttpClient<PaymentProvider>(client =>
{
    client.BaseAddress = new Uri(paymentsUrl.TrimEnd('/') + "/");
    client.Timeout = PaymentProvider.Timeout;
});
builder.Services.AddSingleton<BookingStore>();
builder.Services.AddTransient<BookingProcessor>();
builder.Services.AddHostedService<Reconciler>();

var app = builder.Build();

await Schema.CreateAsync(app.Services.GetRequiredService<NpgsqlDataSource>());

app.MapPost("/events", async (HttpRequest request, BookingStore store) =>
{
    var body = await ReadBodyAsync<CreateEventRequest>(request);
    if (body is null
        || !IsValidText(body.Name)
        || body.Capacity is not >= 0
        || body.PriceCents is not > 0)
    {
        return Error(400, "invalid_request");
    }

    var id = await store.CreateEventAsync(body.Name!, body.Capacity.Value, body.PriceCents.Value);
    return Results.Json(new { eventId = id.ToString() }, statusCode: 201);
});

app.MapGet("/events/{eventId}", async (string eventId, BookingStore store) =>
{
    var found = Guid.TryParse(eventId, out var id) ? await store.GetEventAsync(id) : null;
    return found is null
        ? Error(404, "event_not_found")
        : Results.Json(new
        {
            eventId = found.Id.ToString(),
            name = found.Name,
            capacity = found.Capacity,
            priceCents = found.PriceCents,
            seatsBooked = found.SeatsBooked
        });
});

app.MapPost("/events/{eventId}/bookings", async (string eventId, HttpRequest request, BookingProcessor processor) =>
{
    var key = request.Headers["Idempotency-Key"].ToString();
    var body = await ReadBodyAsync<CreateBookingRequest>(request);
    if (!IsValidText(key) || key.Length > 1000 || body is null || !IsValidText(body.CustomerId))
    {
        return Error(400, "invalid_request");
    }

    Guid? id = Guid.TryParse(eventId, out var parsed) ? parsed : null;

    // Deliberately not tied to the request's cancellation token: once a booking has started,
    // a client that hangs up must not interrupt the payment halfway.
    var booking = await processor.BookAsync(key, id, body.CustomerId!);

    return booking?.Status switch
    {
        BookingStatus.Confirmed => Results.Json(new
        {
            bookingId = booking.Id.ToString(),
            eventId = booking.EventId!.Value.ToString(),
            customerId = booking.CustomerId,
            status = "confirmed"
        }, statusCode: 201),
        BookingStatus.SoldOut => Error(409, "sold_out"),
        BookingStatus.Declined => Error(402, "payment_declined"),
        BookingStatus.EventNotFound => Error(404, "event_not_found"),
        _ => Error(503, "booking_not_completed")
    };
});

app.Run();

static IResult Error(int status, string error) => Results.Json(new { error }, statusCode: status);

// PostgreSQL text cannot hold NUL characters.
static bool IsValidText(string? value) => !string.IsNullOrWhiteSpace(value) && !value.Contains('\0');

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
