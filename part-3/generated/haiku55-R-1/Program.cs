using System.Text.Json;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("Postgres")
    ?? throw new InvalidOperationException("Missing configuration: ConnectionStrings:Postgres");
var paymentsBaseUrl = builder.Configuration["Payments:BaseUrl"]
    ?? throw new InvalidOperationException("Missing configuration: Payments:BaseUrl");

var dataSource = NpgsqlDataSource.Create(connectionString);
builder.Services.AddSingleton(dataSource);

builder.Services.AddHttpClient<PaymentClient>(client =>
{
    client.BaseAddress = new Uri(paymentsBaseUrl.TrimEnd('/') + "/");
    client.Timeout = TimeSpan.FromSeconds(10);
});
builder.Services.AddTransient<BookingWorkflow>();
builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
});

var app = builder.Build();

await Database.InitializeAsync(dataSource);

app.MapPost("/events", async (CreateEventRequest? request, NpgsqlDataSource db) =>
{
    if (request is null
        || string.IsNullOrWhiteSpace(request.Name)
        || request.Capacity is null or <= 0
        || request.PriceCents is null or < 0)
    {
        return Results.BadRequest(new { error = "invalid_request" });
    }

    var eventId = Guid.NewGuid();
    await using var conn = await db.OpenConnectionAsync();
    await using var cmd = new NpgsqlCommand(
        "INSERT INTO events (id, name, capacity, price_cents) VALUES (@id, @name, @capacity, @priceCents)",
        conn);
    cmd.Parameters.AddWithValue("id", eventId);
    cmd.Parameters.AddWithValue("name", request.Name!);
    cmd.Parameters.AddWithValue("capacity", request.Capacity!.Value);
    cmd.Parameters.AddWithValue("priceCents", request.PriceCents!.Value);
    await cmd.ExecuteNonQueryAsync();

    return Results.Json(new { eventId = eventId.ToString() }, statusCode: 201);
});

app.MapGet("/events/{eventId}", async (string eventId, NpgsqlDataSource db) =>
{
    if (!Guid.TryParse(eventId, out var id))
    {
        return Results.NotFound(new { error = "event_not_found" });
    }

    await using var conn = await db.OpenConnectionAsync();
    await using var cmd = new NpgsqlCommand(
        """
        SELECT e.name, e.capacity, e.price_cents,
               (SELECT COUNT(*)::int FROM booking_requests b
                 WHERE b.event_id = e.id AND b.status = 'confirmed')
          FROM events e
         WHERE e.id = @id
        """,
        conn);
    cmd.Parameters.AddWithValue("id", id);

    await using var reader = await cmd.ExecuteReaderAsync();
    if (!await reader.ReadAsync())
    {
        return Results.NotFound(new { error = "event_not_found" });
    }

    return Results.Ok(new EventView(
        id.ToString(),
        reader.GetString(0),
        reader.GetInt32(1),
        reader.GetInt32(2),
        reader.GetInt32(3)));
});

app.MapPost("/events/{eventId}/bookings", async (
    string eventId,
    HttpRequest http,
    BookingRequest? body,
    BookingWorkflow workflow) =>
{
    var idempotencyKey = http.Headers["Idempotency-Key"].ToString();
    if (string.IsNullOrWhiteSpace(idempotencyKey) || idempotencyKey.Length > 255)
    {
        return Results.BadRequest(new { error = "invalid_request" });
    }
    if (body is null || string.IsNullOrWhiteSpace(body.CustomerId))
    {
        return Results.BadRequest(new { error = "invalid_request" });
    }
    if (!Guid.TryParse(eventId, out var parsedEventId))
    {
        return Results.NotFound(new { error = "event_not_found" });
    }

    var result = await workflow.BookAsync(parsedEventId, body.CustomerId, idempotencyKey);

    return result.Outcome switch
    {
        BookingOutcome.Confirmed => Results.Json(
            new BookingResponse(
                result.BookingId.ToString(),
                result.EventId.ToString(),
                result.CustomerId,
                "confirmed"),
            statusCode: 201),
        BookingOutcome.SoldOut => Results.Json(new { error = "sold_out" }, statusCode: 409),
        BookingOutcome.PaymentDeclined => Results.Json(new { error = "payment_declined" }, statusCode: 402),
        BookingOutcome.EventNotFound => Results.NotFound(new { error = "event_not_found" }),
        BookingOutcome.KeyReused => Results.Json(new { error = "idempotency_key_reused" }, statusCode: 409),
        _ => Results.Json(new { error = "booking_not_completed" }, statusCode: 503),
    };
});

app.Run();
