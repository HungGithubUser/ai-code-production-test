using Dapper;
using Npgsql;

namespace BookingService;

public static class BookingStatus
{
    public const string Pending = "pending";             // holds a seat, payment outcome not yet known
    public const string Confirmed = "confirmed";         // holds a seat, paid
    public const string Declined = "declined";           // final, no seat
    public const string SoldOut = "sold_out";            // final, no seat
    public const string EventNotFound = "event_not_found"; // final, no seat
}

public sealed class Booking
{
    public string Id { get; set; } = "";
    public string EventId { get; set; } = "";
    public string CustomerId { get; set; } = "";
    public long AmountCents { get; set; }
    public string Status { get; set; } = "";
    public int ChargeAttempt { get; set; }
}

public sealed class EventView
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public int Capacity { get; set; }
    public long PriceCents { get; set; }
    public long SeatsBooked { get; set; }
}

public sealed class Store(NpgsqlDataSource db)
{
    private const string BookingColumns = """
        id AS Id, event_id AS EventId, customer_id AS CustomerId, amount_cents AS AmountCents,
        status AS Status, charge_attempt AS ChargeAttempt
        """;

    public async Task CreateSchemaAsync()
    {
        await using var connection = await db.OpenConnectionAsync();
        await using var tx = await connection.BeginTransactionAsync();
        // Both instances may start at once; the lock makes them take turns.
        await connection.ExecuteAsync("SELECT pg_advisory_xact_lock(727274)", transaction: tx);
        await connection.ExecuteAsync("""
            CREATE TABLE IF NOT EXISTS events (
                id          text PRIMARY KEY,
                name        text NOT NULL,
                capacity    integer NOT NULL CHECK (capacity >= 0),
                price_cents bigint NOT NULL CHECK (price_cents >= 0)
            );
            CREATE TABLE IF NOT EXISTS bookings (
                id              text PRIMARY KEY,
                idempotency_key text NOT NULL UNIQUE,
                event_id        text NOT NULL,  -- no foreign key: "event not found" results are stored too
                customer_id     text NOT NULL,
                amount_cents    bigint NOT NULL,
                status          text NOT NULL,
                charge_attempt  integer NOT NULL DEFAULT 0,
                charge_id       text,
                last_tried_at   timestamptz NOT NULL DEFAULT now()
            );
            CREATE INDEX IF NOT EXISTS bookings_event_status ON bookings (event_id, status);
            CREATE INDEX IF NOT EXISTS bookings_pending ON bookings (last_tried_at) WHERE status = 'pending';
            """, transaction: tx);
        await tx.CommitAsync();
    }

    public async Task<string> CreateEventAsync(string name, int capacity, long priceCents)
    {
        var id = Guid.NewGuid().ToString("N");
        await using var connection = await db.OpenConnectionAsync();
        await connection.ExecuteAsync(
            "INSERT INTO events (id, name, capacity, price_cents) VALUES (@id, @name, @capacity, @priceCents)",
            new { id, name, capacity, priceCents });
        return id;
    }

    public async Task<EventView?> GetEventAsync(string id)
    {
        await using var connection = await db.OpenConnectionAsync();
        return await connection.QuerySingleOrDefaultAsync<EventView>("""
            SELECT id AS Id, name AS Name, capacity AS Capacity, price_cents AS PriceCents,
                   (SELECT count(*) FROM bookings b WHERE b.event_id = e.id AND b.status = 'confirmed') AS SeatsBooked
            FROM events e WHERE id = @id
            """, new { id });
    }

    /// <summary>
    /// Returns the booking stored under this key, creating it if the key is new.
    /// Returns null, storing nothing, when every free seat is held by a payment still in progress.
    /// </summary>
    public async Task<Booking?> FindOrReserveAsync(string eventId, string key, string customerId)
    {
        await using var connection = await db.OpenConnectionAsync();
        if (await FindByKeyAsync(connection, key) is { } existing)
            return existing;

        await using var tx = await connection.BeginTransactionAsync();

        // The row lock serializes all seat decisions for one event, across both instances.
        var seats = await connection.QuerySingleOrDefaultAsync<EventView>(
            "SELECT capacity AS Capacity, price_cents AS PriceCents FROM events WHERE id = @eventId FOR UPDATE",
            new { eventId }, tx);

        // Another request with this key may have committed while we waited for the lock.
        if (await FindByKeyAsync(connection, key) is { } raced)
            return raced;

        var status = BookingStatus.EventNotFound;
        if (seats is not null)
        {
            var (confirmed, pending) = await connection.QuerySingleAsync<(long, long)>("""
                SELECT count(*) FILTER (WHERE status = 'confirmed'), count(*) FILTER (WHERE status = 'pending')
                FROM bookings WHERE event_id = @eventId
                """, new { eventId }, tx);

            if (confirmed >= seats.Capacity) status = BookingStatus.SoldOut;
            else if (confirmed + pending >= seats.Capacity) return null;
            else status = BookingStatus.Pending;
        }

        await connection.ExecuteAsync("""
            INSERT INTO bookings (id, idempotency_key, event_id, customer_id, amount_cents, status)
            VALUES (@id, @key, @eventId, @customerId, @amount, @status)
            ON CONFLICT (idempotency_key) DO NOTHING
            """,
            new
            {
                id = Guid.NewGuid().ToString("N"),
                key,
                eventId,
                customerId,
                amount = seats?.PriceCents ?? 0,
                status,
            }, tx);
        await tx.CommitAsync();

        return await FindByKeyAsync(connection, key)
               ?? throw new InvalidOperationException("Booking disappeared after insert.");
    }

    private static Task<Booking?> FindByKeyAsync(NpgsqlConnection connection, string key) =>
        connection.QuerySingleOrDefaultAsync<Booking>(
            $"SELECT {BookingColumns} FROM bookings WHERE idempotency_key = @key", new { key });

    /// <summary>Loads a booking and records that it is being worked on now.</summary>
    public async Task<Booking> TouchAsync(string bookingId)
    {
        await using var connection = await db.OpenConnectionAsync();
        return await connection.QuerySingleAsync<Booking>(
            $"UPDATE bookings SET last_tried_at = now() WHERE id = @bookingId RETURNING {BookingColumns}",
            new { bookingId });
    }

    /// <summary>Records the charge that pays for this booking. The first one recorded wins.</summary>
    public async Task<string> ClaimChargeAsync(string bookingId, string chargeId)
    {
        await using var connection = await db.OpenConnectionAsync();
        return await connection.QuerySingleAsync<string>(
            "UPDATE bookings SET charge_id = COALESCE(charge_id, @chargeId) WHERE id = @bookingId RETURNING charge_id",
            new { bookingId, chargeId });
    }

    public Task ConfirmAsync(string bookingId) => ExecuteAsync(
        "UPDATE bookings SET status = 'confirmed' WHERE id = @bookingId AND status = 'pending'",
        new { bookingId });

    public Task DeclineAsync(string bookingId) => ExecuteAsync(
        "UPDATE bookings SET status = 'declined' WHERE id = @bookingId AND status = 'pending' AND charge_id IS NULL",
        new { bookingId });

    public Task NextChargeAttemptAsync(string bookingId, int failedAttempt) => ExecuteAsync("""
        UPDATE bookings SET charge_attempt = charge_attempt + 1
        WHERE id = @bookingId AND status = 'pending' AND charge_attempt = @failedAttempt
        """, new { bookingId, failedAttempt });

    /// <summary>Takes pending bookings nobody has worked on lately. Safe to call from both instances.</summary>
    public async Task<IReadOnlyList<string>> TakeStalePendingAsync(TimeSpan age)
    {
        await using var connection = await db.OpenConnectionAsync();
        var ids = await connection.QueryAsync<string>("""
            UPDATE bookings SET last_tried_at = now()
            WHERE id IN (
                SELECT id FROM bookings
                WHERE status = 'pending' AND last_tried_at < now() - make_interval(secs => @seconds)
                ORDER BY last_tried_at
                LIMIT 20
                FOR UPDATE SKIP LOCKED)
            RETURNING id
            """, new { seconds = age.TotalSeconds });
        return ids.AsList();
    }

    private async Task ExecuteAsync(string sql, object parameters)
    {
        await using var connection = await db.OpenConnectionAsync();
        await connection.ExecuteAsync(sql, parameters);
    }
}
