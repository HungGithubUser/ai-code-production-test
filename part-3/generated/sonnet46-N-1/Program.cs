using Dapper;
using Npgsql;

// Map snake_case DB columns to PascalCase C# properties automatically
DefaultTypeMap.MatchNamesWithUnderscores = true;

var builder = WebApplication.CreateBuilder(args);

var paymentsBaseUrl = builder.Configuration["Payments:BaseUrl"]
    ?? throw new InvalidOperationException("Payments:BaseUrl is required");
if (!paymentsBaseUrl.EndsWith('/')) paymentsBaseUrl += '/';

builder.Services.AddSingleton(sp =>
    NpgsqlDataSource.Create(
        sp.GetRequiredService<IConfiguration>().GetConnectionString("Postgres")
            ?? throw new InvalidOperationException("ConnectionStrings:Postgres is required")));

builder.Services.AddHttpClient("payments", client =>
{
    client.BaseAddress = new Uri(paymentsBaseUrl);
});

var app = builder.Build();

await InitDatabase(app.Services.GetRequiredService<NpgsqlDataSource>());

app.MapPost("/events", CreateEvent);
app.MapGet("/events/{eventId}", GetEvent);
app.MapPost("/events/{eventId}/bookings", CreateBooking);

app.Run();

// ── Database initialisation ───────────────────────────────────────────────────

static async Task InitDatabase(NpgsqlDataSource ds)
{
    await using var conn = await ds.OpenConnectionAsync();
    await conn.ExecuteAsync(@"
        CREATE TABLE IF NOT EXISTS events (
            event_id     UUID    PRIMARY KEY,
            name         TEXT    NOT NULL,
            capacity     INTEGER NOT NULL,
            price_cents  INTEGER NOT NULL,
            seats_booked INTEGER NOT NULL DEFAULT 0
        );

        CREATE TABLE IF NOT EXISTS booking_requests (
            idempotency_key TEXT PRIMARY KEY,
            booking_id      UUID        NOT NULL,
            event_id        UUID        NOT NULL REFERENCES events(event_id),
            customer_id     TEXT        NOT NULL,
            status          TEXT        NOT NULL,
            charge_id       TEXT,
            created_at      TIMESTAMPTZ NOT NULL DEFAULT NOW()
        );
    ");
}

// ── Route handlers ────────────────────────────────────────────────────────────

static async Task<IResult> CreateEvent(CreateEventRequest req, NpgsqlDataSource ds)
{
    if (string.IsNullOrWhiteSpace(req.Name) || req.Capacity <= 0 || req.PriceCents < 0)
        return Results.BadRequest();

    var id = Guid.NewGuid();
    await using var conn = await ds.OpenConnectionAsync();
    await conn.ExecuteAsync(
        "INSERT INTO events (event_id, name, capacity, price_cents) VALUES (@id, @name, @capacity, @priceCents)",
        new { id, name = req.Name, capacity = req.Capacity, priceCents = req.PriceCents });

    return Results.Created($"/events/{id}", new { eventId = id.ToString() });
}

static async Task<IResult> GetEvent(string eventId, NpgsqlDataSource ds)
{
    if (!Guid.TryParse(eventId, out var id))
        return Results.NotFound();

    await using var conn = await ds.OpenConnectionAsync();
    var ev = await conn.QuerySingleOrDefaultAsync<EventRow>(
        "SELECT event_id, name, capacity, price_cents, seats_booked FROM events WHERE event_id = @id",
        new { id });

    if (ev is null) return Results.NotFound();

    return Results.Ok(new
    {
        eventId = ev.EventId.ToString(),
        name = ev.Name,
        capacity = ev.Capacity,
        priceCents = ev.PriceCents,
        seatsBooked = ev.SeatsBooked
    });
}

static async Task<IResult> CreateBooking(
    string eventId,
    CreateBookingRequest? req,
    HttpRequest httpReq,
    NpgsqlDataSource ds,
    IHttpClientFactory httpClientFactory)
{
    if (!Guid.TryParse(eventId, out var evId))
        return Results.NotFound();

    if (!httpReq.Headers.TryGetValue("Idempotency-Key", out var idkValues)
        || string.IsNullOrWhiteSpace(idkValues.ToString()))
        return Results.BadRequest(new { error = "missing_idempotency_key" });

    var idk = idkValues.ToString();

    if (req is null || string.IsNullOrWhiteSpace(req.CustomerId))
        return Results.BadRequest(new { error = "missing_customer_id" });

    var customerId = req.CustomerId;

    await using var conn = await ds.OpenConnectionAsync();

    // Verify the event exists before we do anything else.
    var eventExists = await conn.QuerySingleOrDefaultAsync<bool>(
        "SELECT true FROM events WHERE event_id = @evId", new { evId });
    if (!eventExists)
        return Results.NotFound();

    // Atomically claim the idempotency key.
    // If two concurrent requests arrive with the same key, the INSERT blocks
    // on the unique-constraint lock; whichever loses gets inserted=0 and reads
    // the winner's committed record.
    await using var tx = await conn.BeginTransactionAsync();

    var newBookingId = Guid.NewGuid();
    var inserted = await conn.ExecuteAsync(@"
        INSERT INTO booking_requests (idempotency_key, booking_id, event_id, customer_id, status)
        VALUES (@idk, @newBookingId, @evId, @customerId, 'pending')
        ON CONFLICT (idempotency_key) DO NOTHING",
        new { idk, newBookingId, evId, customerId }, tx);

    if (inserted == 0)
    {
        // Another request already claimed this key — return its cached result.
        await tx.RollbackAsync();
        var existing = await conn.QuerySingleAsync<BookingRequestRow>(@"
            SELECT idempotency_key, booking_id, event_id, customer_id, status, charge_id
            FROM booking_requests WHERE idempotency_key = @idk",
            new { idk });
        return await ApplyStatus(existing, ds, httpClientFactory);
    }

    // We own this key. Try to reserve a seat atomically.
    var seatOk = await conn.ExecuteAsync(@"
        UPDATE events SET seats_booked = seats_booked + 1
        WHERE event_id = @evId AND seats_booked < capacity",
        new { evId }, tx);

    if (seatOk == 0)
    {
        // No seat available; persist so retries get the same 409.
        await conn.ExecuteAsync(
            "UPDATE booking_requests SET status = 'sold_out' WHERE idempotency_key = @idk",
            new { idk }, tx);
        await tx.CommitAsync();
        return Results.Json(new { error = "sold_out" }, statusCode: 409);
    }

    // Seat reserved; transaction committed. Proceed to payment.
    await tx.CommitAsync();

    return await ApplyStatus(
        new BookingRequestRow
        {
            IdempotencyKey = idk,
            BookingId = newBookingId,
            EventId = evId,
            CustomerId = customerId,
            Status = "pending"
        },
        ds, httpClientFactory);
}

// ── Status dispatch ───────────────────────────────────────────────────────────

static Task<IResult> ApplyStatus(BookingRequestRow b, NpgsqlDataSource ds, IHttpClientFactory f) =>
    b.Status switch
    {
        "confirmed"        => Task.FromResult(ConfirmedResult(b)),
        "payment_declined" => Task.FromResult(Results.Json(new { error = "payment_declined" }, statusCode: 402)),
        "sold_out"         => Task.FromResult(Results.Json(new { error = "sold_out" },         statusCode: 409)),
        "pending"          => ChargeAndConfirm(b, ds, f),
        _                  => Task.FromResult(Results.StatusCode(500))
    };

static IResult ConfirmedResult(BookingRequestRow b) =>
    Results.Created($"/events/{b.EventId}/bookings/{b.BookingId}", new
    {
        bookingId  = b.BookingId.ToString(),
        eventId    = b.EventId.ToString(),
        customerId = b.CustomerId,
        status     = "confirmed"
    });

// ── Payment orchestration ─────────────────────────────────────────────────────

static async Task<IResult> ChargeAndConfirm(
    BookingRequestRow booking, NpgsqlDataSource ds, IHttpClientFactory factory)
{
    await using var conn = await ds.OpenConnectionAsync();

    // Fetch the price (events are immutable, so this is always stable).
    var priceCents = await conn.QuerySingleOrDefaultAsync<int?>(
        "SELECT price_cents FROM events WHERE event_id = @evId",
        new { evId = booking.EventId });
    if (priceCents is null)
        return Results.StatusCode(500);

    // Call the payment provider. We forward our idempotency key so the
    // provider deduplicates retries — no double-charge on retry.
    var client = factory.CreateClient("payments");
    var request = new HttpRequestMessage(HttpMethod.Post, "charges")
    {
        Content = JsonContent.Create(new
        {
            customerId  = booking.CustomerId,
            amountCents = priceCents.Value,
            reference   = booking.BookingId.ToString()
        })
    };
    request.Headers.TryAddWithoutValidation("Idempotency-Key", booking.IdempotencyKey);

    HttpResponseMessage response;
    try { response = await client.SendAsync(request); }
    catch { return Results.StatusCode(502); }

    if ((int)response.StatusCode == 402)
    {
        // Payment declined — release the reserved seat in one transaction so
        // a crash between the two updates never leaks a seat.
        await using var tx = await conn.BeginTransactionAsync();
        var rows = await conn.ExecuteAsync(
            "UPDATE booking_requests SET status = 'payment_declined' WHERE idempotency_key = @key AND status = 'pending'",
            new { key = booking.IdempotencyKey }, tx);
        if (rows > 0)
        {
            await conn.ExecuteAsync(
                "UPDATE events SET seats_booked = seats_booked - 1 WHERE event_id = @evId",
                new { evId = booking.EventId }, tx);
        }
        await tx.CommitAsync();
        return Results.Json(new { error = "payment_declined" }, statusCode: 402);
    }

    if (!response.IsSuccessStatusCode)
        return Results.StatusCode(502);

    var charge = await response.Content.ReadFromJsonAsync<ChargeResponse>();
    if (charge is null)
        return Results.StatusCode(502);

    // Confirm. Guard with AND status='pending' so a concurrent retry that
    // also reached here doesn't flip a row that's already confirmed.
    await conn.ExecuteAsync(
        "UPDATE booking_requests SET status = 'confirmed', charge_id = @chargeId WHERE idempotency_key = @key AND status = 'pending'",
        new { chargeId = charge.ChargeId, key = booking.IdempotencyKey });

    return ConfirmedResult(booking);
}

// ── Models ────────────────────────────────────────────────────────────────────

record CreateEventRequest(string Name, int Capacity, int PriceCents);
record CreateBookingRequest(string? CustomerId);

class EventRow
{
    public Guid   EventId     { get; set; }
    public string Name        { get; set; } = "";
    public int    Capacity    { get; set; }
    public int    PriceCents  { get; set; }
    public int    SeatsBooked { get; set; }
}

class BookingRequestRow
{
    public string  IdempotencyKey { get; set; } = "";
    public Guid    BookingId      { get; set; }
    public Guid    EventId        { get; set; }
    public string  CustomerId     { get; set; } = "";
    public string  Status         { get; set; } = "";
    public string? ChargeId       { get; set; }
}

class ChargeResponse
{
    public string ChargeId { get; set; } = "";
    public string Status   { get; set; } = "";
}
