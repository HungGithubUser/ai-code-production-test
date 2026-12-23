using BookingService;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddSingleton(services =>
{
    var configuration = services.GetRequiredService<IConfiguration>();
    var connectionString = new NpgsqlConnectionStringBuilder(
        configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException("ConnectionStrings:Postgres is not configured."));

    // Two instances share the database; stay below PostgreSQL's default of 100 connections.
    // Npgsql's default pool size (100) is lowered; any other configured size is kept.
    if (connectionString.MaxPoolSize == 100 && connectionString.MinPoolSize <= 40)
        connectionString.MaxPoolSize = 40;

    return NpgsqlDataSource.Create(connectionString.ConnectionString);
});

builder.Services.AddHttpClient<PaymentClient>((services, client) =>
{
    var baseUrl = services.GetRequiredService<IConfiguration>()["Payments:BaseUrl"]
        ?? throw new InvalidOperationException("Payments:BaseUrl is not configured.");
    client.BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/");
    client.Timeout = BookingProcessor.PaymentTimeout;
});

builder.Services.AddSingleton<BookingStore>();
builder.Services.AddTransient<BookingProcessor>();
builder.Services.AddHostedService<Reconciler>();

var app = builder.Build();

await app.Services.GetRequiredService<BookingStore>().InitializeAsync();

app.MapPost("/events", async (CreateEventRequest request, BookingStore store) =>
{
    if (string.IsNullOrWhiteSpace(request.Name)
        || request.Capacity is not { } capacity || capacity < 0
        || request.PriceCents is not { } priceCents || priceCents < 0)
        return Error(400, "invalid_request");

    var id = await store.CreateEventAsync(request.Name, capacity, priceCents);
    return Results.Json(new { eventId = id.ToString("N") }, statusCode: 201);
});

app.MapGet("/events/{eventId}", async (string eventId, BookingStore store) =>
{
    if (!Guid.TryParse(eventId, out var id) || await store.GetEventAsync(id) is not { } found)
        return Error(404, "not_found");

    return Results.Json(new
    {
        eventId = found.Id.ToString("N"),
        name = found.Name,
        capacity = found.Capacity,
        priceCents = found.PriceCents,
        seatsBooked = found.SeatsBooked
    });
});

// The request's cancellation token is deliberately not used: once started, a booking is finished
// even if the client disconnects.
app.MapPost("/events/{eventId}/bookings", async (
    string eventId, BookingRequest? body, HttpRequest request, BookingStore store, BookingProcessor processor) =>
{
    var key = request.Headers["Idempotency-Key"].ToString();
    if (string.IsNullOrWhiteSpace(key) || key.Length > 500 || string.IsNullOrWhiteSpace(body?.CustomerId))
        return Error(400, "invalid_request");

    // A used key always yields the result of its first request, whatever this request says.
    var booking = await store.FindByKeyAsync(key);
    if (booking is null)
    {
        if (!Guid.TryParse(eventId, out var id)) return Error(404, "not_found");

        var reservation = await processor.ReserveAsync(id, key, body.CustomerId);
        if (reservation.SeatsHeld) return Error(503, "booking_in_progress");
        booking = reservation.Booking;
        if (booking is null) return Error(404, "not_found");
    }

    booking = await processor.CompleteAsync(booking);

    return booking.Status switch
    {
        BookingStatus.Confirmed => Results.Json(new
        {
            bookingId = booking.Id.ToString("N"),
            eventId = booking.EventId.ToString("N"),
            customerId = booking.CustomerId,
            status = booking.Status
        }, statusCode: 201),
        BookingStatus.SoldOut => Error(409, "sold_out"),
        BookingStatus.Declined => Error(402, "payment_declined"),
        _ => Error(503, "booking_not_completed")
    };
});

app.Run();

static IResult Error(int status, string code) => Results.Json(new { error = code }, statusCode: status);

record CreateEventRequest(string? Name, int? Capacity, long? PriceCents);

record BookingRequest(string? CustomerId);
