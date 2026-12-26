using BookingService;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("Postgres");
if (string.IsNullOrWhiteSpace(connectionString))
    throw new InvalidOperationException("Configuration key 'ConnectionStrings:Postgres' is required.");

var paymentsBaseUrl = builder.Configuration["Payments:BaseUrl"];
if (string.IsNullOrWhiteSpace(paymentsBaseUrl))
    throw new InvalidOperationException("Configuration key 'Payments:BaseUrl' is required.");

// Malformed JSON is a plain 400 in every environment.
builder.Services.Configure<RouteHandlerOptions>(o => o.ThrowOnBadRequest = false);

builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(connectionString));
builder.Services.AddSingleton<BookingStore>();
builder.Services.AddSingleton(sp => new PaymentClient(
    new Uri(paymentsBaseUrl.TrimEnd('/') + "/"),
    sp.GetRequiredService<ILogger<PaymentClient>>()));
builder.Services.AddSingleton<BookingProcessor>();
builder.Services.AddHostedService<RecoveryWorker>();

var app = builder.Build();

await app.Services.GetRequiredService<BookingStore>().CreateSchemaAsync();

app.MapPost("/events", async (CreateEventRequest? body, BookingStore store) =>
{
    if (body?.Name is not { } name || string.IsNullOrWhiteSpace(name) || name.Contains('\0'))
        return Error(400, "name_required");
    if (body.Capacity is not { } capacity || capacity < 0)
        return Error(400, "invalid_capacity");
    if (body.PriceCents is not { } priceCents || priceCents < 0)
        return Error(400, "invalid_price");

    var eventId = await store.CreateEventAsync(name, capacity, priceCents);
    return Results.Json(new { eventId }, statusCode: 201);
});

app.MapGet("/events/{eventId}", async (string eventId, BookingStore store) =>
{
    var found = Guid.TryParse(eventId, out var id) ? await store.GetEventAsync(id) : null;
    return found is null ? Error(404, "event_not_found") : Results.Json(found);
});

app.MapPost("/events/{eventId}/bookings",
    async (string eventId, BookingRequest? body, HttpRequest request, BookingProcessor processor) =>
{
    var key = request.Headers["Idempotency-Key"].ToString();
    if (string.IsNullOrWhiteSpace(key))
        return Error(400, "idempotency_key_required");
    // Keys are stored in a unique index, which has a maximum entry size.
    if (key.Length > 500)
        return Error(400, "idempotency_key_too_long");
    if (body?.CustomerId is not { } customerId || string.IsNullOrWhiteSpace(customerId) || customerId.Contains('\0'))
        return Error(400, "customer_id_required");
    if (!Guid.TryParse(eventId, out var id))
        return Error(404, "event_not_found");

    // Deliberately not tied to RequestAborted: a booking that has started is
    // carried through even when the client disconnects.
    var result = await processor.BookAsync(id, key, customerId);

    return result.Outcome switch
    {
        BookOutcome.Confirmed => Results.Json(new
        {
            bookingId = result.Booking!.Id,
            eventId = result.Booking.EventId,
            customerId = result.Booking.CustomerId,
            status = "confirmed",
        }, statusCode: 201),
        BookOutcome.SoldOut => Error(409, "sold_out"),
        BookOutcome.Declined => Error(402, "payment_declined"),
        BookOutcome.UnknownEvent => Error(404, "event_not_found"),
        _ => Error(503, "booking_not_completed"),
    };
});

app.Run();

static IResult Error(int statusCode, string error) => Results.Json(new { error }, statusCode: statusCode);

record CreateEventRequest(string? Name, int? Capacity, long? PriceCents);

record BookingRequest(string? CustomerId);
