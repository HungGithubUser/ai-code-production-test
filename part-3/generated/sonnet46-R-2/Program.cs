using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Dapper;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

builder.Services.ConfigureHttpJsonOptions(opts =>
{
    opts.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
    opts.SerializerOptions.PropertyNameCaseInsensitive = true;
    opts.SerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
});

var pgCs = builder.Configuration.GetConnectionString("Postgres")
    ?? throw new InvalidOperationException("ConnectionStrings:Postgres is required");
var dataSource = NpgsqlDataSource.Create(pgCs);
builder.Services.AddSingleton(dataSource);

builder.Services.AddHttpClient("payments", (sp, client) =>
{
    var baseUrl = sp.GetRequiredService<IConfiguration>()["Payments:BaseUrl"]
        ?? throw new InvalidOperationException("Payments:BaseUrl is required");
    client.BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/");
});

var app = builder.Build();

// Serializer options used when calling the payment provider
var payJson = new JsonSerializerOptions
{
    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
};

// ── Database initialisation ──────────────────────────────────────────────────
{
    await using var conn = await dataSource.OpenConnectionAsync();
    await conn.ExecuteAsync("""
        CREATE TABLE IF NOT EXISTS events (
            event_id   UUID PRIMARY KEY,
            name       TEXT    NOT NULL,
            capacity   INTEGER NOT NULL,
            price_cents INTEGER NOT NULL
        );

        CREATE TABLE IF NOT EXISTS bookings (
            booking_id      UUID PRIMARY KEY,
            event_id        UUID    NOT NULL REFERENCES events(event_id),
            customer_id     TEXT    NOT NULL,
            status          TEXT    NOT NULL,
            idempotency_key TEXT    NOT NULL,
            charge_id       TEXT,
            created_at      TIMESTAMPTZ NOT NULL DEFAULT NOW(),
            CONSTRAINT uq_booking_idempotency_key UNIQUE (idempotency_key)
        );
    """);
}

// ── POST /events ─────────────────────────────────────────────────────────────
app.MapPost("/events", async (CreateEventRequest req, NpgsqlDataSource db) =>
{
    if (string.IsNullOrWhiteSpace(req.Name) || req.Capacity <= 0 || req.PriceCents < 0)
        return Results.BadRequest();

    var eventId = Guid.NewGuid();
    await using var conn = await db.OpenConnectionAsync();
    await conn.ExecuteAsync(
        "INSERT INTO events (event_id, name, capacity, price_cents) VALUES (@EventId, @Name, @Capacity, @PriceCents)",
        new { EventId = eventId, Name = req.Name, Capacity = req.Capacity, PriceCents = req.PriceCents });

    return Results.Json(new CreateEventResponse(eventId.ToString()), statusCode: 201);
});

// ── GET /events/{eventId} ────────────────────────────────────────────────────
app.MapGet("/events/{eventId}", async (string eventId, NpgsqlDataSource db) =>
{
    if (!Guid.TryParse(eventId, out var id))
        return Results.NotFound();

    await using var conn = await db.OpenConnectionAsync();
    var ev = await conn.QueryFirstOrDefaultAsync<EventRow>(
        "SELECT event_id, name, capacity, price_cents FROM events WHERE event_id = @Id",
        new { Id = id });

    if (ev is null) return Results.NotFound();

    var seatsBooked = await conn.ExecuteScalarAsync<int>(
        "SELECT COUNT(*) FROM bookings WHERE event_id = @Id AND status = 'confirmed'",
        new { Id = id });

    return Results.Ok(new EventResponse(
        ev.event_id.ToString(), ev.name, ev.capacity, ev.price_cents, seatsBooked));
});

// ── POST /events/{eventId}/bookings ──────────────────────────────────────────
app.MapPost("/events/{eventId}/bookings",
    async (string eventId, HttpRequest httpReq, NpgsqlDataSource db, IHttpClientFactory httpFactory) =>
{
    if (!Guid.TryParse(eventId, out var evId))
        return Results.NotFound();

    if (!httpReq.Headers.TryGetValue("Idempotency-Key", out var ikvs) ||
        string.IsNullOrWhiteSpace(ikvs.ToString()))
        return Results.BadRequest(new ErrorBody("missing_idempotency_key"));

    var idemKey = ikvs.ToString();

    BookingRequest? req;
    try { req = await httpReq.ReadFromJsonAsync<BookingRequest>(payJson); }
    catch { return Results.BadRequest(new ErrorBody("invalid_body")); }

    if (req is null || string.IsNullOrWhiteSpace(req.CustomerId))
        return Results.BadRequest(new ErrorBody("missing_customer_id"));

    var payments = httpFactory.CreateClient("payments");

    await using var conn = await db.OpenConnectionAsync();

    // ── idempotency: check for existing record ────────────────────────────
    var existing = await conn.QueryFirstOrDefaultAsync<BookingRow>(
        """
        SELECT booking_id, event_id, customer_id, status, charge_id, idempotency_key
        FROM bookings WHERE idempotency_key = @Key
        """,
        new { Key = idemKey });

    if (existing is not null)
        return await ResolveExisting(existing, conn, payments, db);

    // ── new booking: lock event and check capacity ────────────────────────
    var bookingId = Guid.NewGuid();

    await using var tx = await conn.BeginTransactionAsync();
    try
    {
        var ev = await conn.QueryFirstOrDefaultAsync<EventRow>(
            "SELECT event_id, capacity, price_cents FROM events WHERE event_id = @Id FOR UPDATE",
            new { Id = evId }, tx);

        if (ev is null) { await tx.RollbackAsync(); return Results.NotFound(); }

        // Pending bookings created within last 5 min count toward capacity to prevent
        // overselling while payment is in-flight; older pending rows are assumed abandoned.
        var taken = await conn.ExecuteScalarAsync<int>(
            """
            SELECT COUNT(*) FROM bookings
            WHERE event_id = @Id
              AND (status = 'confirmed'
                   OR (status = 'pending' AND created_at > NOW() - INTERVAL '5 minutes'))
            """,
            new { Id = evId }, tx);

        if (taken >= ev.capacity)
        {
            // Persist so retry gets the same 409.
            await conn.ExecuteAsync(
                "INSERT INTO bookings (booking_id, event_id, customer_id, status, idempotency_key) VALUES (@BookingId, @EventId, @CustomerId, 'sold_out', @Key)",
                new { BookingId = bookingId, EventId = evId, CustomerId = req.CustomerId, Key = idemKey }, tx);
            await tx.CommitAsync();
            return Results.Json(new ErrorBody("sold_out"), statusCode: 409);
        }

        await conn.ExecuteAsync(
            "INSERT INTO bookings (booking_id, event_id, customer_id, status, idempotency_key) VALUES (@BookingId, @EventId, @CustomerId, 'pending', @Key)",
            new { BookingId = bookingId, EventId = evId, CustomerId = req.CustomerId, Key = idemKey }, tx);

        await tx.CommitAsync();

        return await ChargeAndFinalize(bookingId, evId, req.CustomerId, ev.price_cents, idemKey, conn, payments);
    }
    catch (PostgresException pgEx) when (pgEx.SqlState == "23505") // unique key race
    {
        try { await tx.RollbackAsync(); } catch { /* ignore */ }

        var race = await conn.QueryFirstOrDefaultAsync<BookingRow>(
            "SELECT booking_id, event_id, customer_id, status, charge_id, idempotency_key FROM bookings WHERE idempotency_key = @Key",
            new { Key = idemKey });

        return race is null ? Results.StatusCode(500) : await ResolveExisting(race, conn, payments, db);
    }
    catch
    {
        try { await tx.RollbackAsync(); } catch { /* ignore */ }
        throw;
    }
});

app.Run();

// ── Helpers ───────────────────────────────────────────────────────────────────

async Task<IResult> ResolveExisting(BookingRow b, NpgsqlConnection conn, HttpClient payments, NpgsqlDataSource db)
{
    switch (b.status)
    {
        case "confirmed":
            return Results.Json(new BookingResponse(b.booking_id.ToString(), b.event_id.ToString(), b.customer_id, "confirmed"), statusCode: 201);
        case "sold_out":
            return Results.Json(new ErrorBody("sold_out"), statusCode: 409);
        case "declined":
            return Results.Json(new ErrorBody("payment_declined"), statusCode: 402);
        case "pending":
        case "failed":
            return await RecoverBooking(b, conn, payments, db);
        default:
            return Results.StatusCode(500);
    }
}

async Task<IResult> RecoverBooking(BookingRow b, NpgsqlConnection conn, HttpClient payments, NpgsqlDataSource db)
{
    // Check whether payment succeeded despite our record being uncertain.
    try
    {
        var chargesResp = await payments.GetAsync(
            $"charges?reference={Uri.EscapeDataString(b.booking_id.ToString())}");
        if (chargesResp.IsSuccessStatusCode)
        {
            var body = await chargesResp.Content.ReadAsStringAsync();
            var list = JsonSerializer.Deserialize<ChargesListResponse>(body, payJson);
            var ok = list?.Charges?.FirstOrDefault(c => c.Status == "succeeded");
            if (ok is not null)
            {
                await conn.ExecuteAsync(
                    "UPDATE bookings SET status = 'confirmed', charge_id = @ChargeId WHERE booking_id = @BookingId",
                    new { ChargeId = ok.ChargeId, BookingId = b.booking_id });
                return Results.Json(new BookingResponse(b.booking_id.ToString(), b.event_id.ToString(), b.customer_id, "confirmed"), statusCode: 201);
            }
        }
    }
    catch { /* fall through to retry */ }

    // Retrieve event price for the retry charge.
    await using var conn2 = await db.OpenConnectionAsync();
    var ev = await conn2.QueryFirstOrDefaultAsync<EventRow>(
        "SELECT price_cents FROM events WHERE event_id = @Id", new { Id = b.event_id });

    if (ev is null) return Results.StatusCode(500);

    return await ChargeAndFinalize(b.booking_id, b.event_id, b.customer_id, ev.price_cents, b.idempotency_key, conn, payments);
}

async Task<IResult> ChargeAndFinalize(
    Guid bookingId, Guid eventId, string customerId, int amountCents,
    string paymentKey, NpgsqlConnection conn, HttpClient payments)
{
    try
    {
        var payload = JsonSerializer.Serialize(new
        {
            customerId,
            amountCents,
            reference = bookingId.ToString()
        }, payJson);

        using var req = new HttpRequestMessage(HttpMethod.Post, "charges")
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json")
        };
        req.Headers.Add("Idempotency-Key", paymentKey);

        var resp = await payments.SendAsync(req);
        var respBody = await resp.Content.ReadAsStringAsync();

        if (resp.StatusCode == HttpStatusCode.Created)
        {
            var charge = JsonSerializer.Deserialize<ChargeResponse>(respBody, payJson);
            await conn.ExecuteAsync(
                "UPDATE bookings SET status = 'confirmed', charge_id = @ChargeId WHERE booking_id = @BookingId",
                new { ChargeId = charge!.ChargeId, BookingId = bookingId });
            return Results.Json(new BookingResponse(bookingId.ToString(), eventId.ToString(), customerId, "confirmed"), statusCode: 201);
        }

        if (resp.StatusCode == HttpStatusCode.PaymentRequired)
        {
            await conn.ExecuteAsync(
                "UPDATE bookings SET status = 'declined' WHERE booking_id = @BookingId",
                new { BookingId = bookingId });
            return Results.Json(new ErrorBody("payment_declined"), statusCode: 402);
        }

        // Any other payment provider response: mark failed so client can retry.
        await conn.ExecuteAsync(
            "UPDATE bookings SET status = 'failed' WHERE booking_id = @BookingId",
            new { BookingId = bookingId });
        return Results.StatusCode(502);
    }
    catch
    {
        try
        {
            await conn.ExecuteAsync(
                "UPDATE bookings SET status = 'failed' WHERE booking_id = @BookingId",
                new { BookingId = bookingId });
        }
        catch { /* best-effort */ }
        return Results.StatusCode(500);
    }
}

// ── DTOs (request / response) ─────────────────────────────────────────────────

record CreateEventRequest(string Name, int Capacity, int PriceCents);
record CreateEventResponse(string EventId);
record EventResponse(string EventId, string Name, int Capacity, int PriceCents, int SeatsBooked);
record BookingRequest(string CustomerId);
record BookingResponse(string BookingId, string EventId, string CustomerId, string Status);
record ErrorBody(string Error);

// ── Database row types ────────────────────────────────────────────────────────

record EventRow
{
    public Guid   event_id    { get; init; }
    public string name        { get; init; } = "";
    public int    capacity    { get; init; }
    public int    price_cents { get; init; }
}

record BookingRow
{
    public Guid    booking_id      { get; init; }
    public Guid    event_id        { get; init; }
    public string  customer_id     { get; init; } = "";
    public string  status          { get; init; } = "";
    public string? charge_id       { get; init; }
    public string  idempotency_key { get; init; } = "";
}

// ── Payment provider response types ──────────────────────────────────────────

record ChargeResponse(string ChargeId, string Status);
record ChargesListResponse(List<ChargeDetail>? Charges);
record ChargeDetail(string ChargeId, string CustomerId, int AmountCents, string Reference, string Status);
