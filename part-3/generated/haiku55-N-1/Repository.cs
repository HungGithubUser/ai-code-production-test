using Npgsql;

namespace BookingService;

public sealed record EventView(string EventId, string Name, int Capacity, long PriceCents, int SeatsBooked);

/// <summary>
/// Booking states:
///   reserved  - seat held, payment not yet resolved (counts against capacity)
///   confirmed - paid (counts against capacity)
///   declined  - provider declined the card; seat released
///   sold_out  - no seat was free when the key was first used; result is kept for idempotent replies
///   expired   - reservation timed out without a charge; seat released, any late charge is refunded
/// </summary>
public sealed record BookingRecord(
    string BookingId,
    string IdempotencyKey,
    string EventId,
    string CustomerId,
    string Status,
    long AmountCents,
    string? ChargeId);

public sealed class Repository(NpgsqlDataSource db)
{
    private const long SchemaLockKey = 727365001;
    private const string BookingColumns =
        "booking_id, idempotency_key, event_id, customer_id, status, amount_cents, charge_id";

    private static readonly string[] SchemaStatements =
    [
        """
        CREATE TABLE IF NOT EXISTS events (
            event_id    text PRIMARY KEY,
            name        text NOT NULL,
            capacity    integer NOT NULL CHECK (capacity > 0),
            price_cents bigint NOT NULL CHECK (price_cents >= 0)
        )
        """,
        """
        CREATE TABLE IF NOT EXISTS bookings (
            booking_id      text PRIMARY KEY,
            idempotency_key text NOT NULL UNIQUE,
            event_id        text NOT NULL REFERENCES events (event_id),
            customer_id     text NOT NULL,
            status          text NOT NULL CHECK (status IN ('reserved', 'confirmed', 'declined', 'sold_out', 'expired')),
            amount_cents    bigint NOT NULL,
            charge_id       text NULL,
            created_at      timestamptz NOT NULL DEFAULT now(),
            reconciled_at   timestamptz NULL
        )
        """,
        "CREATE INDEX IF NOT EXISTS ix_bookings_event_status ON bookings (event_id, status)",
        "CREATE INDEX IF NOT EXISTS ix_bookings_status_created ON bookings (status, created_at)",
    ];

    public async Task EnsureSchemaAsync(CancellationToken ct = default)
    {
        // Two instances may start at the same time; serialise the DDL with an advisory lock.
        await using var conn = await db.OpenConnectionAsync(ct);

        await using (var lockCmd = new NpgsqlCommand("SELECT pg_advisory_lock(@key)", conn))
        {
            lockCmd.Parameters.AddWithValue("key", SchemaLockKey);
            await lockCmd.ExecuteNonQueryAsync(ct);
        }

        try
        {
            foreach (var sql in SchemaStatements)
            {
                await using var cmd = new NpgsqlCommand(sql, conn);
                await cmd.ExecuteNonQueryAsync(ct);
            }
        }
        finally
        {
            await using var unlock = new NpgsqlCommand("SELECT pg_advisory_unlock(@key)", conn);
            unlock.Parameters.AddWithValue("key", SchemaLockKey);
            await unlock.ExecuteNonQueryAsync(ct);
        }
    }

    public async Task<string> CreateEventAsync(string name, int capacity, long priceCents, CancellationToken ct)
    {
        var eventId = Guid.NewGuid().ToString();
        await ExecuteAsync(
            "INSERT INTO events (event_id, name, capacity, price_cents) VALUES (@id, @name, @capacity, @price)",
            ct,
            ("id", eventId), ("name", name), ("capacity", capacity), ("price", priceCents));
        return eventId;
    }

    public async Task<EventView?> GetEventAsync(string eventId, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand(
            """
            SELECT e.event_id, e.name, e.capacity, e.price_cents,
                   (SELECT COUNT(*)::int FROM bookings b
                     WHERE b.event_id = e.event_id AND b.status = 'confirmed')
            FROM events e
            WHERE e.event_id = @id
            """);
        cmd.Parameters.AddWithValue("id", eventId);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
            return null;

        return new EventView(
            reader.GetString(0),
            reader.GetString(1),
            reader.GetInt32(2),
            reader.GetInt64(3),
            reader.GetInt32(4));
    }

    /// <summary>
    /// Stores the booking for this idempotency key, or returns the one already stored.
    /// Returns null when the event does not exist. The new row is 'reserved' when a seat is free,
    /// otherwise 'sold_out'. Capacity is checked under a row lock on the event, so concurrent
    /// requests across instances cannot oversell.
    /// </summary>
    public async Task<BookingRecord?> ReserveSeatAsync(string eventId, string customerId, string idempotencyKey, CancellationToken ct)
    {
        try
        {
            return await ReserveInTransactionAsync(eventId, customerId, idempotencyKey, ct);
        }
        catch (PostgresException ex) when (ex.SqlState == "23505") // unique_violation on idempotency_key
        {
            // A concurrent request stored this key first (only possible for a different event).
            var existing = await GetBookingByKeyAsync(idempotencyKey, ct);
            if (existing is null)
                throw;
            return existing;
        }
    }

    private async Task<BookingRecord?> ReserveInTransactionAsync(string eventId, string customerId, string key, CancellationToken ct)
    {
        await using var conn = await db.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        // Lock the event row. All reservations for one event queue here, across both instances.
        int capacity;
        long priceCents;
        await using (var cmd = new NpgsqlCommand(
            "SELECT capacity, price_cents FROM events WHERE event_id = @id FOR UPDATE", conn, tx))
        {
            cmd.Parameters.AddWithValue("id", eventId);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct))
                return null; // rolled back on dispose
            capacity = reader.GetInt32(0);
            priceCents = reader.GetInt64(1);
        }

        var existing = await FindBookingByKeyInTransactionAsync(conn, tx, key, ct);
        if (existing is not null)
            return existing; // nothing written; rolled back on dispose

        // Seats taken = reserved + confirmed. Declined, expired and sold_out rows hold no seat.
        int held;
        await using (var cmd = new NpgsqlCommand(
            "SELECT COUNT(*)::int FROM bookings WHERE event_id = @id AND status IN ('reserved', 'confirmed')", conn, tx))
        {
            cmd.Parameters.AddWithValue("id", eventId);
            held = Convert.ToInt32(await cmd.ExecuteScalarAsync(ct));
        }

        var soldOut = held >= capacity;
        var booking = new BookingRecord(
            Guid.NewGuid().ToString(),
            key,
            eventId,
            customerId,
            soldOut ? "sold_out" : "reserved",
            priceCents,
            null);

        await using (var cmd = new NpgsqlCommand(
            "INSERT INTO bookings (booking_id, idempotency_key, event_id, customer_id, status, amount_cents) " +
            "VALUES (@booking, @key, @evt, @customer, @status, @amount)", conn, tx))
        {
            cmd.Parameters.AddWithValue("booking", booking.BookingId);
            cmd.Parameters.AddWithValue("key", key);
            cmd.Parameters.AddWithValue("evt", eventId);
            cmd.Parameters.AddWithValue("customer", customerId);
            cmd.Parameters.AddWithValue("status", booking.Status);
            cmd.Parameters.AddWithValue("amount", priceCents);
            await cmd.ExecuteNonQueryAsync(ct);
        }

        await tx.CommitAsync(ct);
        return booking;
    }

    public async Task<BookingRecord?> GetBookingAsync(string bookingId, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand($"SELECT {BookingColumns} FROM bookings WHERE booking_id = @id");
        cmd.Parameters.AddWithValue("id", bookingId);
        return await ReadBookingAsync(cmd, ct);
    }

    public async Task<BookingRecord?> GetBookingByKeyAsync(string idempotencyKey, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand($"SELECT {BookingColumns} FROM bookings WHERE idempotency_key = @key");
        cmd.Parameters.AddWithValue("key", idempotencyKey);
        return await ReadBookingAsync(cmd, ct);
    }

    /// <summary>Reserved -> confirmed. Returns false if the booking was no longer reserved.</summary>
    public async Task<bool> ConfirmAsync(string bookingId, string chargeId, CancellationToken ct) =>
        await ExecuteAsync(
            "UPDATE bookings SET status = 'confirmed', charge_id = @charge WHERE booking_id = @id AND status = 'reserved'",
            ct,
            ("id", bookingId), ("charge", chargeId)) == 1;

    /// <summary>Reserved -> declined. Returns false if the booking was no longer reserved.</summary>
    public async Task<bool> MarkDeclinedAsync(string bookingId, CancellationToken ct) =>
        await ExecuteAsync(
            "UPDATE bookings SET status = 'declined' WHERE booking_id = @id AND status = 'reserved'",
            ct,
            ("id", bookingId)) == 1;

    /// <summary>Reserved -> expired, only if still reserved and older than the cutoff.</summary>
    public async Task<bool> ExpireAsync(string bookingId, DateTimeOffset cutoff, CancellationToken ct) =>
        await ExecuteAsync(
            "UPDATE bookings SET status = 'expired' WHERE booking_id = @id AND status = 'reserved' AND created_at < @cutoff",
            ct,
            ("id", bookingId), ("cutoff", cutoff)) == 1;

    public async Task MarkReconciledAsync(string bookingId, CancellationToken ct)
    {
        await ExecuteAsync(
            "UPDATE bookings SET reconciled_at = now() WHERE booking_id = @id",
            ct,
            ("id", bookingId));
    }

    public Task<List<BookingRecord>> FindStaleReservationsAsync(DateTimeOffset cutoff, int limit, CancellationToken ct) =>
        QueryBookingsAsync(
            $"SELECT {BookingColumns} FROM bookings WHERE status = 'reserved' AND created_at < @cutoff " +
            "ORDER BY created_at LIMIT @limit",
            ct,
            ("cutoff", cutoff), ("limit", limit));

    public Task<List<BookingRecord>> FindUnreconciledExpiredAsync(int limit, CancellationToken ct) =>
        QueryBookingsAsync(
            $"SELECT {BookingColumns} FROM bookings WHERE status = 'expired' AND reconciled_at IS NULL " +
            "ORDER BY created_at LIMIT @limit",
            ct,
            ("limit", limit));

    private async Task<BookingRecord?> FindBookingByKeyInTransactionAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, string key, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand(
            $"SELECT {BookingColumns} FROM bookings WHERE idempotency_key = @key", conn, tx);
        cmd.Parameters.AddWithValue("key", key);
        return await ReadBookingAsync(cmd, ct);
    }

    private static async Task<BookingRecord?> ReadBookingAsync(NpgsqlCommand cmd, CancellationToken ct)
    {
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
            return null;
        return ToBooking(reader);
    }

    private async Task<List<BookingRecord>> QueryBookingsAsync(
        string sql, CancellationToken ct, params (string Name, object Value)[] args)
    {
        await using var cmd = db.CreateCommand(sql);
        foreach (var (name, value) in args)
            cmd.Parameters.AddWithValue(name, value);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var list = new List<BookingRecord>();
        while (await reader.ReadAsync(ct))
            list.Add(ToBooking(reader));
        return list;
    }

    private async Task<int> ExecuteAsync(string sql, CancellationToken ct, params (string Name, object Value)[] args)
    {
        await using var cmd = db.CreateCommand(sql);
        foreach (var (name, value) in args)
            cmd.Parameters.AddWithValue(name, value);
        return await cmd.ExecuteNonQueryAsync(ct);
    }

    private static BookingRecord ToBooking(NpgsqlDataReader reader) => new(
        reader.GetString(0),
        reader.GetString(1),
        reader.GetString(2),
        reader.GetString(3),
        reader.GetString(4),
        reader.GetInt64(5),
        reader.IsDBNull(6) ? null : reader.GetString(6));
}
