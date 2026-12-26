using Npgsql;

namespace BookingService;

public sealed class Repository(NpgsqlDataSource dataSource)
{
    private const string BookingColumns =
        "SELECT id, idempotency_key, event_id, customer_id, status, charge_id FROM bookings";

    public async Task InsertEventAsync(string id, string name, int capacity, int priceCents, CancellationToken ct)
    {
        await using var cmd = dataSource.CreateCommand(
            "INSERT INTO events (id, name, capacity, price_cents) VALUES (@id, @name, @capacity, @price)");
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("name", name);
        cmd.Parameters.AddWithValue("capacity", capacity);
        cmd.Parameters.AddWithValue("price", priceCents);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<EventRecord?> GetEventAsync(string id, CancellationToken ct)
    {
        await using var cmd = dataSource.CreateCommand(
            """
            SELECT e.id, e.name, e.capacity, e.price_cents,
                   (SELECT count(*) FROM bookings b WHERE b.event_id = e.id AND b.status = 'confirmed')
            FROM events e
            WHERE e.id = @id
            """);
        cmd.Parameters.AddWithValue("id", id);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
            return null;

        return new EventRecord(
            reader.GetString(0),
            reader.GetString(1),
            reader.GetInt32(2),
            reader.GetInt32(3),
            (int)reader.GetInt64(4));
    }

    public async Task<BookingRecord?> GetBookingAsync(string bookingId, CancellationToken ct)
    {
        await using var cmd = dataSource.CreateCommand(BookingColumns + " WHERE id = @id");
        cmd.Parameters.AddWithValue("id", bookingId);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? ReadBooking(reader) : null;
    }

    /// <summary>
    /// Finds the booking for an idempotency key, or claims a seat for a new one.
    /// Returns null when the event does not exist. Otherwise returns a booking that is
    /// either already decided (confirmed, declined, sold_out) or newly created as processing.
    /// </summary>
    public async Task<BookingRecord?> ClaimSeatAsync(
        string eventId, string idempotencyKey, string customerId, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        // Locking the event row serializes all seat claims for this event, across every instance.
        // Without this lock, two instances could both count one free seat.
        int capacity;
        await using (var lockCmd = Command(conn, tx, "SELECT capacity FROM events WHERE id = @id FOR UPDATE"))
        {
            lockCmd.Parameters.AddWithValue("id", eventId);
            if (await lockCmd.ExecuteScalarAsync(ct) is not int locked)
                return null; // unknown event; the transaction is rolled back on disposal
            capacity = locked;
        }

        var existing = await FindByKeyAsync(conn, tx, idempotencyKey, ct);
        if (existing is not null)
        {
            await tx.CommitAsync(ct);
            return existing;
        }

        long held;
        await using (var countCmd = Command(conn, tx,
            "SELECT count(*) FROM bookings WHERE event_id = @event AND status IN ('processing', 'confirmed')"))
        {
            countCmd.Parameters.AddWithValue("event", eventId);
            held = Convert.ToInt64(await countCmd.ExecuteScalarAsync(ct));
        }

        var status = held < capacity ? BookingStatus.Processing : BookingStatus.SoldOut;

        var booking = new BookingRecord(
            Guid.NewGuid().ToString(), idempotencyKey, eventId, customerId, status, null);

        if (!await InsertBookingAsync(conn, tx, booking, ct))
        {
            // Another request with the same key (for another event) committed first.
            var winner = await FindByKeyAsync(conn, tx, idempotencyKey, ct);
            await tx.CommitAsync(ct);
            return winner;
        }

        await tx.CommitAsync(ct);
        return booking;
    }

    /// <summary>
    /// Stores the payment decision for a booking that is still processing.
    /// Returns the status now stored, which is the status of an earlier decision if one was already made.
    /// </summary>
    public async Task<string> FinishProcessingAsync(string bookingId, string status, string? chargeId, CancellationToken ct)
    {
        await using (var update = dataSource.CreateCommand(
            "UPDATE bookings SET status = @status, charge_id = @charge, updated_at = now() " +
            "WHERE id = @id AND status = 'processing'"))
        {
            update.Parameters.AddWithValue("status", status);
            update.Parameters.AddWithValue("charge", (object?)chargeId ?? DBNull.Value);
            update.Parameters.AddWithValue("id", bookingId);
            await update.ExecuteNonQueryAsync(ct);
        }

        await using var read = dataSource.CreateCommand("SELECT status FROM bookings WHERE id = @id");
        read.Parameters.AddWithValue("id", bookingId);
        var stored = await read.ExecuteScalarAsync(ct)
            ?? throw new InvalidOperationException($"Booking {bookingId} does not exist.");
        return (string)stored;
    }

    public async Task<List<string>> FindStaleProcessingIdsAsync(TimeSpan age, int limit, CancellationToken ct)
    {
        await using var cmd = dataSource.CreateCommand(
            "SELECT id FROM bookings WHERE status = 'processing' AND created_at < now() - @age " +
            "ORDER BY created_at LIMIT @limit");
        cmd.Parameters.AddWithValue("age", age);
        cmd.Parameters.AddWithValue("limit", limit);

        var ids = new List<string>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            ids.Add(reader.GetString(0));
        }
        return ids;
    }

    private static async Task<BookingRecord?> FindByKeyAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, string idempotencyKey, CancellationToken ct)
    {
        await using var cmd = Command(conn, tx, BookingColumns + " WHERE idempotency_key = @key");
        cmd.Parameters.AddWithValue("key", idempotencyKey);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? ReadBooking(reader) : null;
    }

    private static async Task<bool> InsertBookingAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, BookingRecord booking, CancellationToken ct)
    {
        await using var cmd = Command(conn, tx,
            "INSERT INTO bookings (id, idempotency_key, event_id, customer_id, status) " +
            "VALUES (@id, @key, @event, @customer, @status) " +
            "ON CONFLICT (idempotency_key) DO NOTHING");
        cmd.Parameters.AddWithValue("id", booking.Id);
        cmd.Parameters.AddWithValue("key", booking.IdempotencyKey);
        cmd.Parameters.AddWithValue("event", booking.EventId);
        cmd.Parameters.AddWithValue("customer", booking.CustomerId);
        cmd.Parameters.AddWithValue("status", booking.Status);
        return await cmd.ExecuteNonQueryAsync(ct) == 1;
    }

    private static NpgsqlCommand Command(NpgsqlConnection conn, NpgsqlTransaction tx, string sql)
    {
        var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.Transaction = tx;
        return cmd;
    }

    private static BookingRecord ReadBooking(NpgsqlDataReader reader) => new(
        reader.GetString(0),
        reader.GetString(1),
        reader.GetString(2),
        reader.GetString(3),
        reader.GetString(4),
        reader.IsDBNull(5) ? null : reader.GetString(5));
}
