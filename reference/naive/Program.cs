// Deliberately naive solution. It is used to check that the test harness catches
// the usual mistakes: read-then-write on capacity, no idempotency, no thought for
// a provider that fails after charging.
using System.Net;
using System.Net.Http.Json;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddSingleton(NpgsqlDataSource.Create(builder.Configuration.GetConnectionString("Postgres")!));
builder.Services.AddHttpClient("payments", c => c.BaseAddress = new Uri(builder.Configuration["Payments:BaseUrl"]!.TrimEnd('/') + "/"));
var app = builder.Build();
var db = app.Services.GetRequiredService<NpgsqlDataSource>();

await using (var cmd = db.CreateCommand("""
    SELECT pg_advisory_lock(815002);
    CREATE TABLE IF NOT EXISTS events (id uuid PRIMARY KEY, name text, capacity int, price_cents int);
    CREATE TABLE IF NOT EXISTS bookings (id uuid PRIMARY KEY, event_id uuid, customer_id text);
    SELECT pg_advisory_unlock(815002);
    """))
    await cmd.ExecuteNonQueryAsync();

app.MapPost("/events", async (CreateEvent body) =>
{
    var id = Guid.NewGuid();
    await using var cmd = db.CreateCommand("INSERT INTO events VALUES ($1, $2, $3, $4)");
    cmd.Parameters.AddWithValue(id);
    cmd.Parameters.AddWithValue(body.Name ?? "");
    cmd.Parameters.AddWithValue(body.Capacity);
    cmd.Parameters.AddWithValue(body.PriceCents);
    await cmd.ExecuteNonQueryAsync();
    return Results.Json(new { eventId = id.ToString() }, statusCode: 201);
});

app.MapGet("/events/{eventId:guid}", async (Guid eventId) =>
{
    await using var cmd = db.CreateCommand(
        "SELECT name, capacity, price_cents, (SELECT count(*) FROM bookings WHERE event_id = $1) FROM events WHERE id = $1");
    cmd.Parameters.AddWithValue(eventId);
    await using var r = await cmd.ExecuteReaderAsync();
    if (!await r.ReadAsync()) return Results.NotFound();
    return Results.Ok(new { eventId = eventId.ToString(), name = r.GetString(0), capacity = r.GetInt32(1), priceCents = r.GetInt32(2), seatsBooked = (int)r.GetInt64(3) });
});

app.MapPost("/events/{eventId:guid}/bookings", async (Guid eventId, BookSeat body, IHttpClientFactory http, CancellationToken ct) =>
{
    int capacity, price; long booked;
    await using (var cmd = db.CreateCommand(
        "SELECT capacity, price_cents, (SELECT count(*) FROM bookings WHERE event_id = $1) FROM events WHERE id = $1"))
    {
        cmd.Parameters.AddWithValue(eventId);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return Results.NotFound();
        capacity = r.GetInt32(0); price = r.GetInt32(1); booked = r.GetInt64(2);
    }
    if (booked >= capacity) return Results.Json(new { error = "sold_out" }, statusCode: 409);

    var resp = await http.CreateClient("payments").PostAsJsonAsync("charges",
        new { customerId = body.CustomerId, amountCents = price, reference = "booking" }, ct);
    if (resp.StatusCode == HttpStatusCode.PaymentRequired) return Results.Json(new { error = "payment_declined" }, statusCode: 402);
    if (!resp.IsSuccessStatusCode) return Results.StatusCode(502);

    var id = Guid.NewGuid();
    await using (var ins = db.CreateCommand("INSERT INTO bookings VALUES ($1, $2, $3)"))
    {
        ins.Parameters.AddWithValue(id);
        ins.Parameters.AddWithValue(eventId);
        ins.Parameters.AddWithValue(body.CustomerId!);
        await ins.ExecuteNonQueryAsync(ct);
    }
    return Results.Json(new { bookingId = id.ToString(), eventId = eventId.ToString(), customerId = body.CustomerId, status = "confirmed" }, statusCode: 201);
});

app.Run();

record CreateEvent(string? Name, int Capacity, int PriceCents);
record BookSeat(string? CustomerId);
