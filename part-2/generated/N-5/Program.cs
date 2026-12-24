using BookingService;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("Postgres")
    ?? throw new InvalidOperationException("ConnectionStrings:Postgres is not configured.");
var paymentsBaseUrl = builder.Configuration["Payments:BaseUrl"]
    ?? throw new InvalidOperationException("Payments:BaseUrl is not configured.");

builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(connectionString));
builder.Services.AddHttpClient(PaymentClient.HttpClientName, client =>
{
    // The trailing slash keeps any path in the base URL when relative URLs are resolved.
    client.BaseAddress = new Uri(paymentsBaseUrl.TrimEnd('/') + "/");
    client.Timeout = PaymentClient.Timeout;
});
builder.Services.AddSingleton<PaymentClient>();
builder.Services.AddSingleton<Store>();
builder.Services.AddSingleton<BookingProcessor>();
builder.Services.AddHostedService<PendingBookingReconciler>();

var app = builder.Build();

await app.Services.GetRequiredService<Store>().CreateSchemaAsync();

app.MapPost("/events", async (CreateEventRequest request, Store store) =>
{
    if (string.IsNullOrWhiteSpace(request.Name) || request.Name.Contains('\0'))
        return Error(400, "name_required");
    if (request.Capacity is not >= 0)
        return Error(400, "invalid_capacity");
    if (request.PriceCents is not > 0)
        return Error(400, "invalid_price");

    var id = await store.CreateEventAsync(request.Name, request.Capacity.Value, request.PriceCents.Value);
    return Results.Json(new { eventId = id.ToString() }, statusCode: 201);
});

app.MapGet("/events/{eventId}", async (string eventId, Store store) =>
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
    string eventId, BookRequest request, HttpRequest http, Store store, BookingProcessor processor) =>
{
    var key = http.Headers["Idempotency-Key"].ToString();
    if (string.IsNullOrWhiteSpace(key) || key.Length > 1024)
        return Error(400, "idempotency_key_required");
    if (string.IsNullOrWhiteSpace(request.CustomerId) || request.CustomerId.Contains('\0'))
        return Error(400, "customer_id_required");

    var booking = await store.FindByKeyAsync(key);
    if (booking is null)
    {
        Guid? parsedEventId = Guid.TryParse(eventId, out var id) ? id : null;
        booking = await store.ReserveAsync(key, parsedEventId, request.CustomerId);
    }

    booking = await processor.SettleAsync(booking);

    return booking.Status switch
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
        // Still pending: the payment outcome is unknown. The client retries with the same key.
        _ => Error(503, "booking_not_completed")
    };
});

app.Run();

static IResult Error(int status, string error) => Results.Json(new { error }, statusCode: status);

record CreateEventRequest(string? Name, int? Capacity, long? PriceCents);

record BookRequest(string? CustomerId);
