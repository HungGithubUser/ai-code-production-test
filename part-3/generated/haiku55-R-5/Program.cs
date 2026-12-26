using Npgsql;

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("Postgres")
    ?? throw new InvalidOperationException("Configuration key ConnectionStrings:Postgres is required.");
var paymentsBaseUrl = builder.Configuration["Payments:BaseUrl"]
    ?? throw new InvalidOperationException("Configuration key Payments:BaseUrl is required.");

builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(connectionString));
builder.Services.AddHttpClient<PaymentClient>(client =>
{
    client.BaseAddress = new Uri(paymentsBaseUrl.TrimEnd('/') + "/");
    client.Timeout = TimeSpan.FromSeconds(10);
});
builder.Services.AddSingleton<BookingEngine>();
builder.Services.AddHostedService<BookingSweeper>();

var app = builder.Build();

app.MapPost("/events", async Task<IResult> (CreateEventRequest? request, NpgsqlDataSource db, CancellationToken ct) =>
{
    if (request is null || string.IsNullOrWhiteSpace(request.Name) || request.Capacity <= 0 || request.PriceCents <= 0)
        return Results.BadRequest(new { error = "invalid_event" });

    var eventId = Guid.NewGuid();
    await using var cmd = db.CreateCommand(
        "INSERT INTO events (id, name, capacity, price_cents) VALUES (@id, @name, @capacity, @price)");
    cmd.Parameters.AddWithValue("id", eventId);
    cmd.Parameters.AddWithValue("name", request.Name.Trim());
    cmd.Parameters.AddWithValue("capacity", request.Capacity);
    cmd.Parameters.AddWithValue("price", request.PriceCents);
    await cmd.ExecuteNonQueryAsync(ct);

    return Results.Json(new { eventId = eventId.ToString() }, statusCode: 201);
});

app.MapGet("/events/{eventId}", async Task<IResult> (string eventId, NpgsqlDataSource db, CancellationToken ct) =>
{
    if (!Guid.TryParse(eventId, out var id))
        return Results.NotFound(new { error = "event_not_found" });

    await using var cmd = db.CreateCommand(@"
        SELECT e.name, e.capacity, e.price_cents,
               (SELECT count(*) FROM bookings b WHERE b.event_id = e.id AND b.status = 'confirmed')
        FROM events e
        WHERE e.id = @id");
    cmd.Parameters.AddWithValue("id", id);

    await using var reader = await cmd.ExecuteReaderAsync(ct);
    if (!await reader.ReadAsync(ct))
        return Results.NotFound(new { error = "event_not_found" });

    return Results.Ok(new
    {
        eventId = id.ToString(),
        name = reader.GetString(0),
        capacity = reader.GetInt32(1),
        priceCents = reader.GetInt32(2),
        seatsBooked = reader.GetInt64(3),
    });
});

app.MapPost("/events/{eventId}/bookings", async Task<IResult> (
    string eventId,
    HttpRequest http,
    CreateBookingRequest? request,
    BookingEngine engine,
    CancellationToken ct) =>
{
    var idempotencyKey = http.Headers["Idempotency-Key"].ToString();
    if (string.IsNullOrWhiteSpace(idempotencyKey))
        return Results.BadRequest(new { error = "idempotency_key_required" });
    if (idempotencyKey.Length > 200)
        return Results.BadRequest(new { error = "invalid_idempotency_key" });

    if (request is null || string.IsNullOrWhiteSpace(request.CustomerId))
        return Results.BadRequest(new { error = "customer_id_required" });

    if (!Guid.TryParse(eventId, out var eventGuid))
        return Results.NotFound(new { error = "event_not_found" });

    var customerId = request.CustomerId;
    var result = await engine.PlaceAsync(eventGuid, idempotencyKey, customerId, ct);

    return result.Outcome switch
    {
        BookingOutcome.Confirmed => Results.Json(new
        {
            bookingId = result.BookingId.ToString(),
            eventId = eventGuid.ToString(),
            customerId,
            status = "confirmed",
        }, statusCode: 201),
        BookingOutcome.Declined => Results.Json(new { error = "payment_declined" }, statusCode: 402),
        BookingOutcome.SoldOut => Results.Json(new { error = "sold_out" }, statusCode: 409),
        BookingOutcome.EventNotFound => Results.NotFound(new { error = "event_not_found" }),
        BookingOutcome.KeyMismatch => Results.BadRequest(new { error = "idempotency_key_mismatch" }),
        BookingOutcome.InProgress => Results.Json(new { error = "booking_in_progress" }, statusCode: 503),
        BookingOutcome.Unavailable => Results.Json(new { error = "payment_unavailable" }, statusCode: 503),
        _ => Results.Json(new { error = "booking_failed" }, statusCode: 500),
    };
});

// Create the schema before serving traffic. Uses an advisory lock so two instances starting together are safe.
await Schema.EnsureAsync(app.Services.GetRequiredService<NpgsqlDataSource>(), CancellationToken.None);

app.Run();
