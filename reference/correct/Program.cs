// Reference solution, written with AI tools (this comment first said "hand-written"; corrected). It is used to check the test harness, not as a product.
// What it leaves out on purpose: a background job that finishes or cancels bookings
// left "pending" when no client ever retries.
using System.Net;
using System.Net.Http.Json;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);
var connectionString = builder.Configuration.GetConnectionString("Postgres")
    ?? throw new InvalidOperationException("ConnectionStrings:Postgres is not set");
var paymentsBaseUrl = builder.Configuration["Payments:BaseUrl"]
    ?? throw new InvalidOperationException("Payments:BaseUrl is not set");

builder.Services.AddSingleton(NpgsqlDataSource.Create(connectionString));
builder.Services.AddHttpClient("payments", c =>
{
    c.BaseAddress = new Uri(paymentsBaseUrl.TrimEnd('/') + "/");
    c.Timeout = TimeSpan.FromSeconds(10);
});

var app = builder.Build();
var db = app.Services.GetRequiredService<NpgsqlDataSource>();

// Two instances may start together: take a lock so only one creates the tables at a time.
await using (var conn = await db.OpenConnectionAsync())
await using (var cmd = conn.CreateCommand())
{
    cmd.CommandText = """
        SELECT pg_advisory_lock(815001);
        CREATE TABLE IF NOT EXISTS events (
            id uuid PRIMARY KEY,
            name text NOT NULL,
            capacity int NOT NULL CHECK (capacity >= 0),
            price_cents int NOT NULL CHECK (price_cents >= 0),
            seats_held int NOT NULL DEFAULT 0,
            CHECK (seats_held >= 0 AND seats_held <= capacity)
        );
        CREATE TABLE IF NOT EXISTS bookings (
            id uuid PRIMARY KEY,
            event_id uuid NOT NULL REFERENCES events(id),
            customer_id text NOT NULL,
            idempotency_key text NOT NULL,
            status text NOT NULL CHECK (status IN ('pending', 'confirmed', 'declined')),
            charge_id text NULL,
            created_at timestamptz NOT NULL DEFAULT now(),
            UNIQUE (event_id, idempotency_key)
        );
        SELECT pg_advisory_unlock(815001);
        """;
    await cmd.ExecuteNonQueryAsync();
}

app.MapPost("/events", async (CreateEvent body) =>
{
    if (string.IsNullOrWhiteSpace(body.Name) || body.Capacity < 0 || body.PriceCents < 0)
        return Results.BadRequest(new { error = "invalid_event" });
    var id = Guid.NewGuid();
    await using var cmd = db.CreateCommand("INSERT INTO events (id, name, capacity, price_cents) VALUES ($1, $2, $3, $4)");
    cmd.Parameters.AddWithValue(id);
    cmd.Parameters.AddWithValue(body.Name);
    cmd.Parameters.AddWithValue(body.Capacity);
    cmd.Parameters.AddWithValue(body.PriceCents);
    await cmd.ExecuteNonQueryAsync();
    return Results.Json(new { eventId = id.ToString() }, statusCode: 201);
});

app.MapGet("/events/{eventId}", async (string eventId) =>
{
    if (!Guid.TryParse(eventId, out var id)) return Results.NotFound();
    await using var cmd = db.CreateCommand("""
        SELECT e.name, e.capacity, e.price_cents,
               (SELECT count(*) FROM bookings b WHERE b.event_id = e.id AND b.status = 'confirmed')
        FROM events e WHERE e.id = $1
        """);
    cmd.Parameters.AddWithValue(id);
    await using var r = await cmd.ExecuteReaderAsync();
    if (!await r.ReadAsync()) return Results.NotFound();
    return Results.Ok(new
    {
        eventId = id.ToString(),
        name = r.GetString(0),
        capacity = r.GetInt32(1),
        priceCents = r.GetInt32(2),
        seatsBooked = (int)r.GetInt64(3)
    });
});

app.MapPost("/events/{eventId}/bookings", async (string eventId, BookSeat? body, HttpRequest request, IHttpClientFactory http) =>
{
    var key = request.Headers["Idempotency-Key"].ToString();
    if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(body?.CustomerId))
        return Results.BadRequest(new { error = "idempotency_key_and_customer_id_required" });
    if (!Guid.TryParse(eventId, out var evId)) return Results.NotFound();

    // Nothing below uses the request's cancellation token: once we start, a client
    // that hangs up must not stop us between "charged" and "saved".

    // Step 1: in one transaction, record the booking as pending and hold a seat.
    // The unique (event_id, idempotency_key) makes a repeat find the first row;
    // a repeat that arrives at the same moment waits here until the first commits.
    Guid bookingId;
    string status;
    string customerId;
    int priceCents;
    await using (var conn = await db.OpenConnectionAsync())
    await using (var tx = await conn.BeginTransactionAsync())
    {
        await using (var ev = new NpgsqlCommand("SELECT price_cents FROM events WHERE id = $1", conn, tx))
        {
            ev.Parameters.AddWithValue(evId);
            var price = await ev.ExecuteScalarAsync();
            if (price is null) return Results.NotFound();
            priceCents = (int)price;
        }

        var newId = Guid.NewGuid();
        bool inserted;
        await using (var ins = new NpgsqlCommand("""
            INSERT INTO bookings (id, event_id, customer_id, idempotency_key, status)
            VALUES ($1, $2, $3, $4, 'pending')
            ON CONFLICT (event_id, idempotency_key) DO NOTHING
            """, conn, tx))
        {
            ins.Parameters.AddWithValue(newId);
            ins.Parameters.AddWithValue(evId);
            ins.Parameters.AddWithValue(body!.CustomerId!);
            ins.Parameters.AddWithValue(key);
            inserted = await ins.ExecuteNonQueryAsync() == 1;
        }

        if (inserted)
        {
            // One atomic statement decides who gets a seat. No read-then-write.
            await using var hold = new NpgsqlCommand(
                "UPDATE events SET seats_held = seats_held + 1 WHERE id = $1 AND seats_held < capacity", conn, tx);
            hold.Parameters.AddWithValue(evId);
            if (await hold.ExecuteNonQueryAsync() == 0)
            {
                await tx.RollbackAsync(); // the pending row goes away with it
                return Results.Json(new { error = "sold_out" }, statusCode: 409);
            }
            bookingId = newId;
            status = "pending";
            customerId = body.CustomerId!;
        }
        else
        {
            await using var sel = new NpgsqlCommand(
                "SELECT id, status, customer_id FROM bookings WHERE event_id = $1 AND idempotency_key = $2", conn, tx);
            sel.Parameters.AddWithValue(evId);
            sel.Parameters.AddWithValue(key);
            await using var r = await sel.ExecuteReaderAsync();
            await r.ReadAsync();
            bookingId = r.GetGuid(0);
            status = r.GetString(1);
            customerId = r.GetString(2);
        }
        await tx.CommitAsync();
    }

    if (status == "confirmed") return Confirmed(bookingId, evId, customerId);
    if (status == "declined") return Results.Json(new { error = "payment_declined" }, statusCode: 402);

    // Step 2: charge, with no transaction open. The provider key comes from the saved
    // booking, so every retry (ours, the client's, the other instance's) is the same charge.
    var client = http.CreateClient("payments");
    for (var attempt = 1; attempt <= 3; attempt++)
    {
        try
        {
            using var msg = new HttpRequestMessage(HttpMethod.Post, "charges");
            msg.Headers.Add("Idempotency-Key", $"booking-{bookingId}");
            msg.Content = JsonContent.Create(new { customerId, amountCents = priceCents, reference = $"booking-{bookingId}" });
            using var resp = await client.SendAsync(msg, CancellationToken.None);

            if (resp.StatusCode == HttpStatusCode.Created)
            {
                var charge = await resp.Content.ReadFromJsonAsync<ChargeResult>();
                await using var upd = db.CreateCommand(
                    "UPDATE bookings SET status = 'confirmed', charge_id = $2 WHERE id = $1 AND status = 'pending'");
                upd.Parameters.AddWithValue(bookingId);
                upd.Parameters.AddWithValue((object?)charge?.ChargeId ?? DBNull.Value);
                await upd.ExecuteNonQueryAsync();
                return Confirmed(bookingId, evId, customerId);
            }

            if (resp.StatusCode == HttpStatusCode.PaymentRequired)
            {
                // Step 3 (declined): give the seat back, exactly once.
                await using var conn = await db.OpenConnectionAsync();
                await using var tx = await conn.BeginTransactionAsync();
                await using var upd = new NpgsqlCommand(
                    "UPDATE bookings SET status = 'declined' WHERE id = $1 AND status = 'pending'", conn, tx);
                upd.Parameters.AddWithValue(bookingId);
                if (await upd.ExecuteNonQueryAsync() == 1)
                {
                    await using var rel = new NpgsqlCommand(
                        "UPDATE events SET seats_held = seats_held - 1 WHERE id = $1", conn, tx);
                    rel.Parameters.AddWithValue(evId);
                    await rel.ExecuteNonQueryAsync();
                }
                await tx.CommitAsync();
                return Results.Json(new { error = "payment_declined" }, statusCode: 402);
            }
            // Any other status: unknown outcome. Try again with the same key.
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
        {
            // Timeout or broken connection: unknown outcome. Try again with the same key.
        }
        await Task.Delay(200 * attempt);
    }

    // Still unknown. The booking stays pending and keeps its seat; the client's retry
    // (same key) continues from step 2.
    return Results.Json(new { error = "payment_outcome_unknown" }, statusCode: 503);
});

app.Run();

static IResult Confirmed(Guid bookingId, Guid eventId, string customerId) =>
    Results.Json(new { bookingId = bookingId.ToString(), eventId = eventId.ToString(), customerId, status = "confirmed" }, statusCode: 201);

record CreateEvent(string? Name, int Capacity, int PriceCents);
record BookSeat(string? CustomerId);
record ChargeResult(string? ChargeId, string? Status);
