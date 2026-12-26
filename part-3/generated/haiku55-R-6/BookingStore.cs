using System.Data;
using Npgsql;

namespace BookingService;

/// <summary>
/// PostgreSQL access. Seat allocation is done by locking the event row
/// (SELECT ... FOR UPDATE) before counting and inserting bookings, so
/// "pending + confirmed bookings <= capacity" holds across all instances.
/// </summary>
public sealed class BookingStore(NpgsqlDataSource dataSource)
{
    // Arbitrary constant. Serialises schema creation when two instances start together.
    private const long SchemaLockKey = 718_204_331_552;

    private static readonly string[] SchemaStatements =
    [
        """
        CREATE TABLE IF NOT EXISTS events (
            event_id    uuid PRIMARY KEY,
            name        text NOT NULL,
            capacity    integer NOT NULL CHECK (capacity > 0),
            price_cents bigint NOT NULL CHECK (price_cents > 0)
        )
        """,
        """
        CREATE TABLE IF NOT EXISTS bookings (
            booking_id      uuid PRIMARY KEY,
            event_id        uuid NOT NULL REFERENCES events (event_id),
            customer_id     text NOT NULL,
            idempotency_key text NOT NULL UNIQUE,
            status          text NOT NULL CHECK (status IN ('pending', 'confirmed', 'declined', 'sold_out')),
            charge_id       text NULL,
            created_at      timestamptz NOT NULL DEFAULT now(),
            updated_at      timestamptz NOT NULL DEFAULT now()
        )
        """,
        """
        CREATE INDEX IF NOT EXISTS ix_bookings_event_seats
            ON bookings (event_id)
            WHERE status IN ('pending', 'confirmed')
        """
    ];

    public async Task InitializeAsync(CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        // Transaction-scoped advisory lock: released automatically at commit.
        await using (var lockCmd = conn.CreateCommand())
        {
            lockCmd.Transaction = tx;
            lockCmd.CommandText = "SELECT pg_advisory_xact_lock(@key)";
            lockCmd.Parameters.AddWithValue("key", SchemaLockKey);
            await lockCmd.ExecuteNonQueryAsync(ct);
        }

        foreach (var sql in SchemaStatements)
        {
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = sql;
            await cmd.ExecuteNonQueryAsync(ct);
        }

        await tx.CommitAsync(ct);
    }

    public async Task InsertEventAsync(Guid eventId, string name, int capacity, long priceCents, CancellationToken ct)
    {
        await using var cmd = dataSource.CreateCommand(
            "INSERT INTO events (event_id, name, capacity, price_cents) VALUES (@id, @name, @capacity, @price)");
        cmd.Parameters.AddWithValue("id", eventId);
        cmd.Parameters.AddWithValue("name", name);
        cmd.Parameters.AddWithValue("capacity", capacity);
        cmd.Parameters.AddWithValue("price", priceCents);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<EventView?> GetEventAsync(Guid eventId, CancellationToken ct)
    {
        await using var cmd = dataSource.CreateCommand("""
            SELECT e.event_id, e.name, e.capacity, e.price_cents,
                   (SELECT count(*)::int FROM bookings b
                     WHERE b.event_id = e.event_id AND b.status = 'confirmed')
            FROM events e
            WHERE e.event_id = @id
            """);
        cmd.Parameters.AddWithValue("id", eventId);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
        {
            return null;
        }

        return new EventView(
            reader.GetGuid(0).ToString(),
            reader.GetString(1),
            reader.GetInt32(2),
            reader.GetInt64(3),
            reader.GetInt32(4));
    }

    /// <summary>
    /// Finds or creates the booking for an Idempotency-Key. Creating it reserves a seat
    /// (status pending) or records that the event is sold out. Returns null if the event does not exist.
    /// </summary>
    public async Task<BookingRecord?> PlaceBookingAsync(
        Guid eventId,
        string idempotencyKey,
        string customerId,
        Guid candidateBookingId,
        CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);

        var capacity = await LockEventAsync(conn, tx, eventId, ct);
        if (capacity is null)
        {
            return null;
        }

        // Read after taking the lock: a concurrent request with the same key has either
        // committed (and is visible now) or is waiting for this lock.
        var existing = await FindByKeyAsync(conn, tx, idempotencyKey, ct);
        if (existing is not null)
        {
            return existing;
        }

        var taken = await CountSeatsTakenAsync(conn, tx, eventId, ct);
        var status = taken < capacity.Value ? BookingStatus.Pending : BookingStatus.SoldOut;

        var inserted = await InsertBookingAsync(
            conn, tx, candidateBookingId, eventId, customerId, idempotencyKey, status, ct);
        if (!inserted)
        {
            // Same key was committed concurrently for a different event.
            return await FindByKeyAsync(conn, tx, idempotencyKey, ct)
                ?? throw new InvalidOperationException("Idempotency key conflict without a stored row.");
        }

        await tx.CommitAsync(ct);
        return new BookingRecord(candidateBookingId, eventId, customerId, idempotencyKey, status, null);
    }

    public async Task MarkConfirmedAsync(Guid bookingId, string chargeId, CancellationToken ct)
    {
        await using var cmd = dataSource.CreateCommand("""
            UPDATE bookings
               SET status = 'confirmed', charge_id = @charge, updated_at = now()
             WHERE booking_id = @id AND status = 'pending'
            """);
        cmd.Parameters.AddWithValue("charge", chargeId);
        cmd.Parameters.AddWithValue("id", bookingId);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task MarkDeclinedAsync(Guid bookingId, CancellationToken ct)
    {
        await using var cmd = dataSource.CreateCommand("""
            UPDATE bookings
               SET status = 'declined', updated_at = now()
             WHERE booking_id = @id AND status = 'pending'
            """);
        cmd.Parameters.AddWithValue("id", bookingId);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<List<BookingRecord>> FindStalePendingAsync(int limit, CancellationToken ct)
    {
        // Only bookings older than a minute, so requests still in flight are left alone.
        await using var cmd = dataSource.CreateCommand("""
            SELECT booking_id, event_id, customer_id, idempotency_key, status, charge_id
              FROM bookings
             WHERE status = 'pending' AND created_at < now() - interval '1 minute'
             ORDER BY created_at
             LIMIT @limit
            """);
        cmd.Parameters.AddWithValue("limit", limit);

        var result = new List<BookingRecord>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            result.Add(ReadBooking(reader));
        }
        return result;
    }

    private static async Task<int?> LockEventAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, Guid eventId, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT capacity FROM events WHERE event_id = @id FOR UPDATE";
        cmd.Parameters.AddWithValue("id", eventId);

        var value = await cmd.ExecuteScalarAsync(ct);
        return value is int capacity ? capacity : (int?)null;
    }

    private static async Task<int> CountSeatsTakenAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, Guid eventId, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT count(*)::int FROM bookings WHERE event_id = @id AND status IN ('pending', 'confirmed')";
        cmd.Parameters.AddWithValue("id", eventId);

        return (int)(await cmd.ExecuteScalarAsync(ct))!;
    }

    private static async Task<bool> InsertBookingAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        Guid bookingId,
        Guid eventId,
        string customerId,
        string idempotencyKey,
        BookingStatus status,
        CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO bookings (booking_id, event_id, customer_id, idempotency_key, status)
            VALUES (@bookingId, @eventId, @customerId, @key, @status)
            ON CONFLICT (idempotency_key) DO NOTHING
            RETURNING booking_id
            """;
        cmd.Parameters.AddWithValue("bookingId", bookingId);
        cmd.Parameters.AddWithValue("eventId", eventId);
        cmd.Parameters.AddWithValue("customerId", customerId);
        cmd.Parameters.AddWithValue("key", idempotencyKey);
        cmd.Parameters.AddWithValue("status", ToDb(status));

        // RETURNING yields no row when the key already existed.
        return await cmd.ExecuteScalarAsync(ct) is not null;
    }

    private static async Task<BookingRecord?> FindByKeyAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, string idempotencyKey, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT booking_id, event_id, customer_id, idempotency_key, status, charge_id
              FROM bookings
             WHERE idempotency_key = @key
            """;
        cmd.Parameters.AddWithValue("key", idempotencyKey);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? ReadBooking(reader) : null;
    }

    private static BookingRecord ReadBooking(NpgsqlDataReader reader) => new(
        reader.GetGuid(0),
        reader.GetGuid(1),
        reader.GetString(2),
        reader.GetString(3),
        ParseStatus(reader.GetString(4)),
        reader.IsDBNull(5) ? null : reader.GetString(5));

    private static string ToDb(BookingStatus status) => status switch
    {
        BookingStatus.Pending => "pending",
        BookingStatus.Confirmed => "confirmed",
        BookingStatus.Declined => "declined",
        BookingStatus.SoldOut => "sold_out",
        _ => throw new ArgumentOutOfRangeException(nameof(status))
    };

    private static BookingStatus ParseStatus(string value) => value switch
    {
        "pending" => BookingStatus.Pending,
        "confirmed" => BookingStatus.Confirmed,
        "declined" => BookingStatus.Declined,
        "sold_out" => BookingStatus.SoldOut,
        _ => throw new InvalidOperationException($"Unknown booking status '{value}'.")
    };
}
