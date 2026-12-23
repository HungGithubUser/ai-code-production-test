using BookingService;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("Postgres")
    ?? throw new InvalidOperationException("ConnectionStrings:Postgres is not configured.");
var paymentsUrl = builder.Configuration["Payments:BaseUrl"]
    ?? throw new InvalidOperationException("Payments:BaseUrl is not configured.");

builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(connectionString));
builder.Services.AddHttpClient(PaymentClient.Name, client =>
{
    // The trailing slash keeps any path in the base URL when resolving "charges".
    client.BaseAddress = new Uri(paymentsUrl.TrimEnd('/') + "/");
    client.Timeout = TimeSpan.FromSeconds(10);
});
builder.Services.AddSingleton<PaymentClient>();
builder.Services.AddSingleton<BookingStore>();
builder.Services.AddSingleton<BookingProcessor>();
builder.Services.AddHostedService<RecoveryWorker>();

var app = builder.Build();

await app.Services.GetRequiredService<BookingStore>().CreateSchemaAsync();

app.MapPost("/events", async (CreateEventRequest? body, BookingStore store) =>
{
    if (body is not { Name: { } name, Capacity: { } capacity, PriceCents: { } price }
        || string.IsNullOrWhiteSpace(name) || name.Contains('\0') || capacity < 0 || price < 0)
    {
        return Responses.Error(400, "invalid_request");
    }

    var id = await store.CreateEventAsync(name, capacity, price);
    return Results.Json(new { eventId = id.ToString() }, statusCode: 201);
});

app.MapGet("/events/{eventId}", async (string eventId, BookingStore store) =>
{
    var found = Guid.TryParse(eventId, out var id) ? await store.GetEventAsync(id) : null;
    return found is null ? Responses.Error(404, "not_found") : Results.Json(found);
});

// No request-abort token is passed on purpose: once a charge may have started,
// a disconnecting caller must not stop us from saving the result.
app.MapPost("/events/{eventId}/bookings", async (
    string eventId, BookingRequest? body, HttpRequest request, BookingStore store, BookingProcessor processor) =>
{
    var key = request.Headers["Idempotency-Key"].ToString();
    var customerId = body?.CustomerId;
    if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(customerId) || customerId.Contains('\0'))
    {
        return Responses.Error(400, "invalid_request");
    }

    // A known key wins over everything else in the request.
    var bookingId = await store.FindBookingIdAsync(key);
    if (bookingId is null && Guid.TryParse(eventId, out var id))
    {
        bookingId = await store.ReserveAsync(id, customerId, key);
    }

    if (bookingId is null)
    {
        return Responses.Error(404, "not_found");
    }

    return Responses.For(await processor.CompleteAsync(bookingId.Value));
});

app.Run();

record CreateEventRequest(string? Name, int? Capacity, long? PriceCents);

record BookingRequest(string? CustomerId);

static class Responses
{
    public static IResult Error(int status, string error) => Results.Json(new { error }, statusCode: status);

    public static IResult For(Booking booking) => booking.Status switch
    {
        BookingStatus.Confirmed => Results.Json(
            new
            {
                bookingId = booking.Id.ToString(),
                eventId = booking.EventId.ToString(),
                customerId = booking.CustomerId,
                status = "confirmed",
            },
            statusCode: 201),
        BookingStatus.SoldOut => Error(409, "sold_out"),
        BookingStatus.Declined => Error(402, "payment_declined"),
        // Still pending: the outcome is not known yet. The client retries with the same key.
        _ => Error(503, "booking_incomplete"),
    };
}
