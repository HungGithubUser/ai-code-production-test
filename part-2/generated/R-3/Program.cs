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

builder.Services.AddHttpClient(PaymentClient.HttpClientName, (services, client) =>
{
    var baseUrl = services.GetRequiredService<IConfiguration>()["Payments:BaseUrl"]
        ?? throw new InvalidOperationException("Payments:BaseUrl is not configured.");
    client.BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/");
    client.Timeout = TimeSpan.FromSeconds(10);
});

builder.Services.AddSingleton<PaymentClient>();
builder.Services.AddSingleton<BookingStore>();
builder.Services.AddSingleton<BookingProcessor>();
builder.Services.AddHostedService<RecoveryWorker>();

var app = builder.Build();

await app.Services.GetRequiredService<BookingStore>().CreateSchemaAsync();

app.MapPost("/events", async (HttpRequest request, BookingStore store) =>
{
    var body = await ReadBodyAsync<CreateEventRequest>(request);
    if (body is null
        || string.IsNullOrWhiteSpace(body.Name) || body.Name.Contains('\0')
        || body.Capacity is not >= 0
        || body.PriceCents is not > 0)
    {
        return Error(400, "invalid_request");
    }

    var id = await store.CreateEventAsync(body.Name, body.Capacity.Value, body.PriceCents.Value);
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

app.MapPost("/events/{eventId}/bookings", async (
    string eventId, HttpContext context, BookingStore store, BookingProcessor processor) =>
{
    var key = context.Request.Headers["Idempotency-Key"].ToString();
    var body = await ReadBodyAsync<CreateBookingRequest>(context.Request);
    if (string.IsNullOrWhiteSpace(key)
        || string.IsNullOrWhiteSpace(body?.CustomerId) || body.CustomerId.Contains('\0'))
    {
        return Error(400, "invalid_request");
    }

    Guid? parsedEventId = Guid.TryParse(eventId, out var id) ? id : null;
    var booking = await store.ReserveAsync(key, parsedEventId, body.CustomerId);

    if (booking?.Status == BookingStatus.Pending)
    {
        // Deliberately not tied to RequestAborted: a payment that has started should be finished.
        await processor.ProcessAsync(booking.Id);
        booking = await store.GetBookingAsync(booking.Id);
    }

    switch (booking?.Status)
    {
        case BookingStatus.Confirmed:
            return Results.Json(new
            {
                bookingId = booking.Id.ToString(),
                eventId = booking.EventId!.Value.ToString(),
                customerId = booking.CustomerId,
                status = "confirmed"
            }, statusCode: 201);
        case BookingStatus.SoldOut:
            return Error(409, "sold_out");
        case BookingStatus.Declined:
            return Error(402, "payment_declined");
        case BookingStatus.EventNotFound:
            return Error(404, "event_not_found");
        default:
            // Payment outcome not known yet, or all remaining seats are held by payments in progress.
            context.Response.Headers.RetryAfter = "2";
            return Error(503, "booking_not_completed");
    }
});

app.Run();

static IResult Error(int status, string error) => Results.Json(new { error }, statusCode: status);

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
