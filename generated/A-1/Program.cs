using System.Text.Json;
using BookingService;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddSingleton(services => NpgsqlDataSource.Create(
    services.GetRequiredService<IConfiguration>().GetConnectionString("Postgres")
        ?? throw new InvalidOperationException("ConnectionStrings:Postgres is not configured.")));

builder.Services.AddHttpClient(PaymentClient.HttpClientName, (services, client) =>
{
    var baseUrl = services.GetRequiredService<IConfiguration>()["Payments:BaseUrl"]
        ?? throw new InvalidOperationException("Payments:BaseUrl is not configured.");
    client.BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/");
    client.Timeout = TimeSpan.FromSeconds(10);
});

builder.Services.AddSingleton<BookingStore>();
builder.Services.AddSingleton<PaymentClient>();
builder.Services.AddSingleton<BookingProcessor>();
builder.Services.AddHostedService<PendingBookingRecovery>();

var app = builder.Build();

await app.Services.GetRequiredService<BookingStore>().InitializeAsync();

app.MapPost("/events", async (HttpRequest request, BookingStore store) =>
{
    var body = await ReadBodyAsync<CreateEventRequest>(request);
    if (body is not { Name: { } name, Capacity: >= 0 and var capacity, PriceCents: >= 0 and var price }
        || string.IsNullOrWhiteSpace(name) || name.Contains('\0'))
    {
        return Error(StatusCodes.Status400BadRequest, "invalid_request");
    }

    var id = await store.CreateEventAsync(name, capacity, price);
    return Results.Json(new { eventId = id.ToString() }, statusCode: StatusCodes.Status201Created);
});

app.MapGet("/events/{eventId}", async (string eventId, BookingStore store) =>
{
    var found = Guid.TryParse(eventId, out var id) ? await store.GetEventAsync(id) : null;
    return found is null
        ? Error(StatusCodes.Status404NotFound, "not_found")
        : Results.Json(new
        {
            eventId = found.Id.ToString(),
            name = found.Name,
            capacity = found.Capacity,
            priceCents = found.PriceCents,
            seatsBooked = found.SeatsBooked
        });
});

app.MapPost("/events/{eventId}/bookings",
    async (string eventId, HttpRequest request, BookingStore store, BookingProcessor processor) =>
{
    var key = request.Headers["Idempotency-Key"].ToString();
    var body = await ReadBodyAsync<CreateBookingRequest>(request);
    var customerId = body?.CustomerId;
    if (string.IsNullOrWhiteSpace(key) || key.Length > 500
        || string.IsNullOrWhiteSpace(customerId) || customerId.Contains('\0'))
    {
        return Error(StatusCodes.Status400BadRequest, "invalid_request");
    }

    // A used key answers for its first request, whatever this request says.
    var booking = await store.FindByKeyAsync(key);
    if (booking is null && Guid.TryParse(eventId, out var id))
    {
        booking = await store.ReserveAsync(id, customerId, key);
    }

    if (booking is null) return Error(StatusCodes.Status404NotFound, "not_found");

    if (booking.Status == BookingStatus.Pending) booking = await processor.CompleteAsync(booking.Id);

    return booking.Status switch
    {
        BookingStatus.Confirmed => Results.Json(new
        {
            bookingId = booking.Id.ToString(),
            eventId = booking.EventId.ToString(),
            customerId = booking.CustomerId,
            status = BookingStatus.Confirmed
        }, statusCode: StatusCodes.Status201Created),
        BookingStatus.SoldOut => Error(StatusCodes.Status409Conflict, "sold_out"),
        BookingStatus.Declined => Error(StatusCodes.Status402PaymentRequired, "payment_declined"),
        _ => Error(StatusCodes.Status503ServiceUnavailable, "booking_not_completed")
    };
});

app.Run();

static IResult Error(int statusCode, string error) => Results.Json(new { error }, statusCode: statusCode);

static async Task<T?> ReadBodyAsync<T>(HttpRequest request) where T : class
{
    try
    {
        return await JsonSerializer.DeserializeAsync<T>(
            request.Body, JsonSerializerOptions.Web, request.HttpContext.RequestAborted);
    }
    catch (JsonException)
    {
        return null;
    }
}

record CreateEventRequest(string? Name, int? Capacity, long? PriceCents);

record CreateBookingRequest(string? CustomerId);
