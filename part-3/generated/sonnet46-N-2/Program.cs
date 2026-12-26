using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Dapper;
using Npgsql;

// Map snake_case DB columns to PascalCase C# properties automatically.
DefaultTypeMap.MatchNamesWithUnderscores = true;

var jsonOpts = new JsonSerializerOptions
{
    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
};

var builder = WebApplication.CreateBuilder(args);

builder.Services.ConfigureHttpJsonOptions(o =>
{
    o.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
    o.SerializerOptions.PropertyNameCaseInsensitive = true;
    o.SerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
});

var connStr = builder.Configuration.GetConnectionString("Postgres")
    ?? throw new InvalidOperationException("ConnectionStrings:Postgres is not configured.");

var dataSource = NpgsqlDataSource.Create(connStr);
builder.Services.AddSingleton(dataSource);

builder.Services.AddHttpClient("payments", (sp, client) =>
{
    var baseUrl = sp.GetRequiredService<IConfiguration>()["Payments:BaseUrl"]
        ?? throw new InvalidOperationException("Payments:BaseUrl is not configured.");
    client.BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/");
    client.Timeout = TimeSpan.FromSeconds(30);
});

var app = builder.Build();

// ── Schema migration ────────────────────────────────────────────────────────

await using (var initConn = await dataSource.OpenConnectionAsync())
{
    await initConn.ExecuteAsync("""
        CREATE TABLE IF NOT EXISTS events (
            event_id    UUID        PRIMARY KEY DEFAULT gen_random_uuid(),
            name        TEXT        NOT NULL,
            capacity    INTEGER     NOT NULL,
            price_cents INTEGER     NOT NULL
        );

        CREATE TABLE IF NOT EXISTS bookings (
            booking_id  UUID        PRIMARY KEY,
            event_id    UUID        NOT NULL REFERENCES events(event_id),
            customer_id TEXT        NOT NULL,
            status      TEXT        NOT NULL DEFAULT 'confirmed',
            charge_id   TEXT        NOT NULL,
            created_at  TIMESTAMPTZ NOT NULL DEFAULT NOW()
        );

        CREATE INDEX IF NOT EXISTS ix_bookings_event_confirmed
            ON bookings(event_id) WHERE status = 'confirmed';

        CREATE TABLE IF NOT EXISTS idempotency_records (
            idempotency_key TEXT        PRIMARY KEY,
            event_id        UUID        NOT NULL,
            booking_id      UUID,
            response_status INTEGER,
            response_body   TEXT,
            created_at      TIMESTAMPTZ NOT NULL DEFAULT NOW()
        );
    """);
}

// ── POST /events ────────────────────────────────────────────────────────────

app.MapPost("/events", async (CreateEventRequest req, NpgsqlDataSource db) =>
{
    if (string.IsNullOrWhiteSpace(req.Name) || req.Capacity <= 0 || req.PriceCents < 0)
        return Results.BadRequest(new { error = "invalid_request" });

    await using var conn = await db.OpenConnectionAsync();
    var eventId = await conn.ExecuteScalarAsync<Guid>(
        "INSERT INTO events (name, capacity, price_cents) VALUES (@Name, @Capacity, @PriceCents) RETURNING event_id",
        new { req.Name, req.Capacity, req.PriceCents });

    return Results.Created($"/events/{eventId}", new { eventId = eventId.ToString() });
});

// ── GET /events/{eventId} ───────────────────────────────────────────────────

app.MapGet("/events/{eventId}", async (string eventId, NpgsqlDataSource db) =>
{
    if (!Guid.TryParse(eventId, out var id))
        return Results.NotFound();

    await using var conn = await db.OpenConnectionAsync();
    var row = await conn.QuerySingleOrDefaultAsync(
        """
        SELECT e.event_id,
               e.name,
               e.capacity,
               e.price_cents,
               COUNT(b.booking_id)::int AS seats_booked
        FROM   events e
        LEFT   JOIN bookings b
               ON  b.event_id = e.event_id
               AND b.status   = 'confirmed'
        WHERE  e.event_id = @Id
        GROUP  BY e.event_id, e.name, e.capacity, e.price_cents
        """,
        new { Id = id });

    if (row is null) return Results.NotFound();

    Guid eId = row.event_id;
    return Results.Ok(new
    {
        eventId     = eId.ToString(),
        name        = (string)row.name,
        capacity    = (int)row.capacity,
        priceCents  = (int)row.price_cents,
        seatsBooked = (int)row.seats_booked,
    });
});

// ── POST /events/{eventId}/bookings ─────────────────────────────────────────

app.MapPost("/events/{eventId}/bookings", async (
    string eventId,
    HttpContext ctx,
    NpgsqlDataSource db,
    IHttpClientFactory httpClientFactory) =>
{
    // ── Validate inputs ────────────────────────────────────────────────────
    var idempotencyKey = ctx.Request.Headers["Idempotency-Key"].FirstOrDefault();
    if (string.IsNullOrWhiteSpace(idempotencyKey))
        return Results.BadRequest(new { error = "missing_idempotency_key" });

    if (!Guid.TryParse(eventId, out var evtId))
        return Results.NotFound();

    BookingRequest? body;
    try   { body = await ctx.Request.ReadFromJsonAsync<BookingRequest>(jsonOpts); }
    catch { return Results.BadRequest(new { error = "invalid_body" }); }

    if (string.IsNullOrWhiteSpace(body?.CustomerId))
        return Results.BadRequest(new { error = "missing_customer_id" });

    // booking_id is derived deterministically from the idempotency key so
    // that it also serves as the payment provider's idempotency key; a
    // crash-then-retry always references the same charge.
    var bookingId = DeterministicGuid(idempotencyKey);

    // ── Fast idempotency check (outside transaction) ───────────────────────
    await using (var connFast = await db.OpenConnectionAsync())
    {
        var cached = await connFast.QuerySingleOrDefaultAsync<IdempotencyRecord>(
            "SELECT * FROM idempotency_records WHERE idempotency_key = @Key",
            new { Key = idempotencyKey });

        if (cached?.ResponseStatus is not null)
            return RawJson(cached.ResponseStatus.Value, cached.ResponseBody!);
    }

    // ── Main flow: transaction + row-level event lock ──────────────────────
    await using var conn = await db.OpenConnectionAsync();
    await using var tx  = await conn.BeginTransactionAsync();

    try
    {
        // Lock the event row; this serialises all bookings for this event
        // across both service instances until we commit or roll back.
        var evt = await conn.QuerySingleOrDefaultAsync<EventDto>(
            "SELECT event_id, name, capacity, price_cents FROM events WHERE event_id = @Id FOR UPDATE",
            new { Id = evtId }, tx);

        if (evt is null)
        {
            await tx.RollbackAsync();
            return Results.NotFound();
        }

        // Re-check idempotency inside the lock to handle concurrent requests
        // carrying the same key that both passed the fast check above.
        var cached2 = await conn.QuerySingleOrDefaultAsync<IdempotencyRecord>(
            "SELECT * FROM idempotency_records WHERE idempotency_key = @Key",
            new { Key = idempotencyKey }, tx);

        if (cached2?.ResponseStatus is not null)
        {
            await tx.CommitAsync();
            return RawJson(cached2.ResponseStatus.Value, cached2.ResponseBody!);
        }

        // ── Capacity check ─────────────────────────────────────────────────
        var seatsBooked = await conn.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM bookings WHERE event_id = @EventId AND status = 'confirmed'",
            new { EventId = evtId }, tx);

        if (seatsBooked >= evt.Capacity)
        {
            var soldOutJson = JsonSerializer.Serialize(new { error = "sold_out" }, jsonOpts);
            await conn.ExecuteAsync(
                """
                INSERT INTO idempotency_records
                       (idempotency_key, event_id, response_status, response_body)
                VALUES (@Key, @EventId, 409, @Body)
                ON CONFLICT (idempotency_key)
                DO UPDATE SET response_status = 409, response_body = @Body
                """,
                new { Key = idempotencyKey, EventId = evtId, Body = soldOutJson }, tx);
            await tx.CommitAsync();
            return RawJson(409, soldOutJson);
        }

        // Reserve an idempotency slot so that a concurrent duplicate request
        // that gets the lock after us sees this key and returns the cached result.
        await conn.ExecuteAsync(
            """
            INSERT INTO idempotency_records (idempotency_key, event_id, booking_id)
            VALUES (@Key, @EventId, @BookingId)
            ON CONFLICT (idempotency_key) DO NOTHING
            """,
            new { Key = idempotencyKey, EventId = evtId, BookingId = bookingId }, tx);

        // ── Charge payment (lock is still held) ────────────────────────────
        var payClient  = httpClientFactory.CreateClient("payments");
        var payPayload = JsonSerializer.Serialize(new
        {
            customerId  = body.CustomerId,
            amountCents = evt.PriceCents,
            reference   = bookingId.ToString(),
        }, jsonOpts);

        using var payMsg = new HttpRequestMessage(HttpMethod.Post, "charges")
        {
            Content = new StringContent(payPayload, Encoding.UTF8, "application/json"),
        };
        payMsg.Headers.TryAddWithoutValidation("Idempotency-Key", bookingId.ToString());

        HttpResponseMessage payResp;
        try   { payResp = await payClient.SendAsync(payMsg); }
        catch
        {
            await tx.RollbackAsync();
            return Results.StatusCode(502);
        }

        using (payResp)
        {
            var payStatus = (int)payResp.StatusCode;

            if (payStatus == 201)
            {
                // ── Payment succeeded: persist confirmed booking ────────────
                var chargeJson = await payResp.Content.ReadAsStringAsync();
                var charge     = JsonSerializer.Deserialize<ChargeResponse>(chargeJson, jsonOpts)
                                 ?? throw new InvalidOperationException("Empty charge response.");

                await conn.ExecuteAsync(
                    """
                    INSERT INTO bookings
                           (booking_id, event_id, customer_id, status, charge_id)
                    VALUES (@BookingId, @EventId, @CustomerId, 'confirmed', @ChargeId)
                    ON CONFLICT (booking_id) DO NOTHING
                    """,
                    new { BookingId = bookingId, EventId = evtId, CustomerId = body.CustomerId, ChargeId = charge.ChargeId },
                    tx);

                var successJson = JsonSerializer.Serialize(new
                {
                    bookingId  = bookingId.ToString(),
                    eventId    = evtId.ToString(),
                    customerId = body.CustomerId,
                    status     = "confirmed",
                }, jsonOpts);

                await conn.ExecuteAsync(
                    "UPDATE idempotency_records SET response_status = 201, response_body = @Body WHERE idempotency_key = @Key",
                    new { Key = idempotencyKey, Body = successJson }, tx);

                await tx.CommitAsync();
                return RawJson(201, successJson);
            }
            else if (payStatus == 402)
            {
                // ── Payment declined: no booking, seat stays free ───────────
                var declinedJson = JsonSerializer.Serialize(new { error = "payment_declined" }, jsonOpts);

                await conn.ExecuteAsync(
                    "UPDATE idempotency_records SET response_status = 402, response_body = @Body WHERE idempotency_key = @Key",
                    new { Key = idempotencyKey, Body = declinedJson }, tx);

                await tx.CommitAsync();
                return RawJson(402, declinedJson);
            }
            else
            {
                // Unexpected payment provider error; roll back so the
                // idempotency slot is released and the client can retry.
                await tx.RollbackAsync();
                return Results.StatusCode(502);
            }
        }
    }
    catch (Exception)
    {
        try { await tx.RollbackAsync(); } catch { /* best-effort */ }
        return Results.StatusCode(500);
    }
});

app.Run();

// ── Helpers ──────────────────────────────────────────────────────────────────

static Guid DeterministicGuid(string input)
{
    var hash = SHA256.HashData(Encoding.UTF8.GetBytes(input));
    // Set UUID version 5 and RFC 4122 variant bits so the value is a valid UUID.
    hash[6] = (byte)((hash[6] & 0x0F) | 0x50);
    hash[8] = (byte)((hash[8] & 0x3F) | 0x80);
    return new Guid(hash[..16]);
}

static IResult RawJson(int statusCode, string json) => new RawJsonResult(statusCode, json);

// ── Types ─────────────────────────────────────────────────────────────────────

record CreateEventRequest(string Name, int Capacity, int PriceCents);
record BookingRequest(string? CustomerId);

class EventDto
{
    public Guid   EventId    { get; set; }
    public string Name       { get; set; } = "";
    public int    Capacity   { get; set; }
    public int    PriceCents { get; set; }
    public int    SeatsBooked { get; set; }
}

class IdempotencyRecord
{
    public string  IdempotencyKey { get; set; } = "";
    public Guid    EventId        { get; set; }
    public Guid?   BookingId      { get; set; }
    public int?    ResponseStatus { get; set; }
    public string? ResponseBody   { get; set; }
}

class ChargeResponse
{
    public string ChargeId { get; set; } = "";
    public string Status   { get; set; } = "";
}

// Writes a pre-serialised JSON string with an explicit HTTP status code.
class RawJsonResult(int statusCode, string json) : IResult
{
    public async Task ExecuteAsync(HttpContext ctx)
    {
        ctx.Response.StatusCode  = statusCode;
        ctx.Response.ContentType = "application/json; charset=utf-8";
        await ctx.Response.WriteAsync(json, Encoding.UTF8);
    }
}
