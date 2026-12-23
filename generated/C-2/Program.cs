using System.Text.Json;
using BookingService;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddSingleton(services =>
    NpgsqlDataSource.Create(Required(services.GetRequiredService<IConfiguration>(), "ConnectionStrings:Postgres")));

builder.Services.AddHttpClient<PaymentClient>((services, http) =>
{
    var baseUrl = Required(services.GetRequiredService<IConfiguration>(), "Payments:BaseUrl");
    http.BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/");
    // Must stay well below the payment lease in BookingStore.
    http.Timeout = TimeSpan.FromSeconds(10);
});

builder.Services.AddSingleton<BookingStore>();
builder.Services.AddSingleton<BookingProcessor>();
builder.Services.AddHostedService<PendingBookingRecovery>();

var app = builder.Build();

await app.Services.GetRequiredService<BookingStore>().CreateSchemaAsync();

app.MapPost("/events", async (HttpRequest request, BookingStore store) =>
{
    var body = await ReadBodyAsync<CreateEventRequest>(request);
    if (body is not { Name: { } name, Capacity: int capacity and >= 0, PriceCents: long priceCents and >= 0 }
        || name.Contains('\0'))
    {
        return Error(StatusCodes.Status400BadRequest, "invalid_request");
    }

    var eventId = await store.CreateEventAsync(name, capacity, priceCents);
    return Results.Json(new { eventId }, statusCode: StatusCodes.Status201Created);
});

app.MapGet("/events/{eventId}", async (string eventId, BookingStore store) =>
{
    var found = eventId.Contains('\0') ? null : await store.GetEventAsync(eventId);
    return found is null ? Error(StatusCodes.Status404NotFound, "not_found") : Results.Json(found);
});

app.MapPost("/events/{eventId}/bookings", async (string eventId, HttpRequest request, BookingProcessor processor) =>
{
    var key = request.Headers["Idempotency-Key"].ToString();
    var body = await ReadBodyAsync<CreateBookingRequest>(request);
    var customerId = body?.CustomerId;

    if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(customerId)
        || key.Contains('\0') || customerId.Contains('\0') || eventId.Contains('\0'))
    {
        return Error(StatusCodes.Status400BadRequest, "invalid_request");
    }

    // Deliberately not tied to the request's cancellation token: once a booking has
    // started, a client hanging up must not abandon it halfway through a payment.
    var booking = await processor.BookAsync(key, eventId, customerId);

    return booking.Status switch
    {
        BookingStatus.Confirmed => Results.Json(
            new { bookingId = booking.Id, eventId = booking.EventId, customerId = booking.CustomerId, status = "confirmed" },
            statusCode: StatusCodes.Status201Created),
        BookingStatus.SoldOut => Error(StatusCodes.Status409Conflict, "sold_out"),
        BookingStatus.Declined => Error(StatusCodes.Status402PaymentRequired, "payment_declined"),
        BookingStatus.UnknownEvent => Error(StatusCodes.Status404NotFound, "not_found"),
        // Still pending: the payment outcome is not known yet. The client retries.
        _ => Error(StatusCodes.Status503ServiceUnavailable, "booking_not_completed"),
    };
});

app.Run();

static string Required(IConfiguration configuration, string key) =>
    configuration[key] ?? throw new InvalidOperationException($"Missing configuration value '{key}'.");

static IResult Error(int statusCode, string error) => Results.Json(new { error }, statusCode: statusCode);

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
