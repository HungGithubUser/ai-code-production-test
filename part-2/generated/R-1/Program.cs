using BookingService;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

string Required(string key) =>
    builder.Configuration[key] is { Length: > 0 } value
        ? value
        : throw new InvalidOperationException($"Configuration key '{key}' is missing.");

var connectionString = Required("ConnectionStrings:Postgres");
var paymentsUrl = new Uri(Required("Payments:BaseUrl").TrimEnd('/') + "/");

builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(connectionString));
builder.Services.AddSingleton<BookingStore>();
builder.Services.AddHttpClient<PaymentClient>(client =>
{
    client.BaseAddress = paymentsUrl;
    client.Timeout = TimeSpan.FromSeconds(8);
});
builder.Services.AddTransient<BookingProcessor>();
builder.Services.AddHostedService<PendingBookingWorker>();

var app = builder.Build();

await app.Services.GetRequiredService<BookingStore>().InitializeAsync();

app.MapPost("/events", async (CreateEventRequest request, BookingStore store) =>
{
    if (string.IsNullOrWhiteSpace(request.Name) || request.Capacity is not >= 0 || request.PriceCents is not > 0)
        return Error(400, "invalid_request");

    var id = await store.CreateEventAsync(request.Name, request.Capacity.Value, request.PriceCents.Value);
    return Results.Json(new { eventId = id.ToString() }, statusCode: 201);
});

app.MapGet("/events/{eventId}", async (string eventId, BookingStore store) =>
    Guid.TryParse(eventId, out var id) && await store.GetEventAsync(id) is { } view
        ? Results.Ok(view)
        : Error(404, "not_found"));

app.MapPost("/events/{eventId}/bookings", async (
    string eventId, CreateBookingRequest request, HttpRequest http, BookingStore store, BookingProcessor processor) =>
{
    var key = http.Headers["Idempotency-Key"].ToString();
    if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(request.CustomerId))
        return Error(400, "invalid_request");

    if (!Guid.TryParse(eventId, out var id) ||
        await store.ReserveAsync(key, id, request.CustomerId) is not { } booking)
        return Error(404, "not_found");

    booking = await processor.SettleAsync(booking);

    return booking.Status switch
    {
        BookingStatus.Confirmed => Results.Json(
            new
            {
                bookingId = booking.Id.ToString(),
                eventId = booking.EventId.ToString(),
                customerId = booking.CustomerId,
                status = "confirmed"
            },
            statusCode: 201),
        BookingStatus.SoldOut => Error(409, "sold_out"),
        BookingStatus.Declined => Error(402, "payment_declined"),
        _ => Error(503, "booking_not_completed")
    };
});

app.Run();

static IResult Error(int status, string code) => Results.Json(new { error = code }, statusCode: status);

record CreateEventRequest(string? Name, int? Capacity, long? PriceCents);

record CreateBookingRequest(string? CustomerId);
