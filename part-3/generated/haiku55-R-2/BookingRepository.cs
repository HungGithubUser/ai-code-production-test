using Npgsql;

namespace BookingService;

public static class BookingStates
{
    /// <summary>A seat is held; the payment has not been resolved yet.</summary>
    public const string Reserved = "reserved";
    public const string Confirmed = "confirmed";
    public const string Declined = "declined";
    public const string SoldOut = "sold_out";
}

public sealed record EventRecord(string EventId, string Name, int Capacity, long PriceCents, int SeatsBooked);

/// <summary>One client request (one Idempotency-Key) and the booking it produced.</summary>
public sealed record BookingRecord(
    string IdempotencyKey,
    string BookingId,
    string EventId,
    string CustomerId,
    string State,
    string? ChargeId,
    long PriceCents);

public sealed class BookingRepository(NpgsqlDataSource dataSource)
{
    public async Task<string> CreateEventAsync(string name, int capacity, long priceCents, CancellationToken ct)
    {
        var eventId = Guid.NewGuid().ToString();
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var cmd = Cmd(conn, null,
            "INSERT INTO events (event_id, name, capacity, price_cents) VALUES (@event_id, @name, @capacity, @price_cents)",
            ("event_id", eventId), ("name", name), ("capacity", capacity), ("price_cents", priceCents));
        await cmd.ExecuteNonQueryAsync(ct);
        return eventId;
    }

    public async Task<EventRecord?> GetEventAsync(string eventId, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var cmd = Cmd(conn, null, """
            SELECT e.event_id, e.name, e.capacity, e.price_cents,
                   (SELECT count(*)::int FROM booking_requests b
                     WHERE b.event_id = e.event_id AND b.state = 'confirmed')
              FROM events e
             WHERE e.event_id = @event_id
            """, ("event_id", eventId));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
            return null;

        return new EventRecord(
            reader.GetString(0),
            reader.GetString(1),
            reader.GetInt32(2),
            reader.GetInt64(3),
            reader.GetInt32(4));
    }

    /// <summary>
    /// Returns the booking for this Idempotency-Key, creating it if the key is new.
    /// For a new key, a seat is reserved (state 'reserved') or the request is recorded as 'sold_out'.
    /// Returns null when the event does not exist.
    /// </summary>
    /// <remarks>
    /// The event row is locked with SELECT ... FOR UPDATE, so reservations for one event are serialised
    /// across all instances. Seats held ('reserved' or 'confirmed') therefore never exceed capacity.
    /// </remarks>
    public async Task<BookingRecord?> ReserveAsync(string eventId, string idempotencyKey, string customerId, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        int capacity;
        long priceCents;
        await using (var lockCmd = Cmd(conn, tx,
            "SELECT capacity, price_cents FROM events WHERE event_id = @event_id FOR UPDATE",
            ("event_id", eventId)))
        await using (var reader = await lockCmd.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct))
                return null;

            capacity = reader.GetInt32(0);
            priceCents = reader.GetInt64(1);
        }

        var existing = await FindRequestAsync(conn, tx, idempotencyKey, ct);
        if (existing is not null)
        {
            await tx.CommitAsync(ct);
            return existing;
        }

        int seatsTaken;
        await using (var countCmd = Cmd(conn, tx,
            "SELECT count(*) FROM booking_requests WHERE event_id = @event_id AND state IN ('reserved', 'confirmed')",
            ("event_id", eventId)))
        {
            seatsTaken = Convert.ToInt32(await countCmd.ExecuteScalarAsync(ct));
        }

        var state = seatsTaken < capacity ? BookingStates.Reserved : BookingStates.SoldOut;
        var bookingId = Guid.NewGuid().ToString();

        int inserted;
        await using (var insertCmd = Cmd(conn, tx, """
            INSERT INTO booking_requests (idempotency_key, booking_id, event_id, customer_id, state)
            VALUES (@idempotency_key, @booking_id, @event_id, @customer_id, @state)
            ON CONFLICT (idempotency_key) DO NOTHING
            """,
            ("idempotency_key", idempotencyKey),
            ("booking_id", bookingId),
            ("event_id", eventId),
            ("customer_id", customerId),
            ("state", state)))
        {
            inserted = await insertCmd.ExecuteNonQueryAsync(ct);
        }

        if (inserted == 0)
        {
            // The same key was committed concurrently for another event. Release the event lock
            // first, then read the committed result.
            await tx.RollbackAsync(ct);
            return await ReserveAsync(eventId, idempotencyKey, customerId, ct);
        }

        await tx.CommitAsync(ct);
        return new BookingRecord(idempotencyKey, bookingId, eventId, customerId, state, null, priceCents);
    }

    public Task MarkConfirmedAsync(string idempotencyKey, string chargeId, CancellationToken ct) =>
        ExecuteAsync(
            "UPDATE booking_requests SET state = 'confirmed', charge_id = @charge_id, updated_at = now() " +
            "WHERE idempotency_key = @idempotency_key AND state = 'reserved'",
            ct,
            ("idempotency_key", idempotencyKey),
            ("charge_id", chargeId));

    public Task MarkDeclinedAsync(string idempotencyKey, CancellationToken ct) =>
        ExecuteAsync(
            "UPDATE booking_requests SET state = 'declined', updated_at = now() " +
            "WHERE idempotency_key = @idempotency_key AND state = 'reserved'",
            ct,
            ("idempotency_key", idempotencyKey));

    /// <summary>Reserved requests older than <paramref name="olderThan"/>; the client is presumably not still retrying them.</summary>
    public async Task<List<BookingRecord>> FindStalePendingAsync(TimeSpan olderThan, int limit, CancellationToken ct)
    {
        var result = new List<BookingRecord>();
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var cmd = Cmd(conn, null, """
            SELECT r.idempotency_key, r.booking_id, r.event_id, r.customer_id, r.state, r.charge_id, e.price_cents
              FROM booking_requests r
              JOIN events e ON e.event_id = r.event_id
             WHERE r.state = 'reserved' AND r.updated_at < now() - @age
             ORDER BY r.updated_at
             LIMIT @limit
            """,
            ("age", olderThan), ("limit", limit));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            result.Add(ReadBooking(reader));
        return result;
    }

    private static async Task<BookingRecord?> FindRequestAsync(NpgsqlConnection conn, NpgsqlTransaction tx, string idempotencyKey, CancellationToken ct)
    {
        await using var cmd = Cmd(conn, tx, """
            SELECT r.idempotency_key, r.booking_id, r.event_id, r.customer_id, r.state, r.charge_id, e.price_cents
              FROM booking_requests r
              JOIN events e ON e.event_id = r.event_id
             WHERE r.idempotency_key = @idempotency_key
            """,
            ("idempotency_key", idempotencyKey));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? ReadBooking(reader) : null;
    }

    private async Task ExecuteAsync(string sql, CancellationToken ct, params (string Name, object Value)[] args)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var cmd = Cmd(conn, null, sql, args);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static BookingRecord ReadBooking(NpgsqlDataReader reader) => new(
        reader.GetString(0),
        reader.GetString(1),
        reader.GetString(2),
        reader.GetString(3),
        reader.GetString(4),
        reader.IsDBNull(5) ? null : reader.GetString(5),
        reader.GetInt64(6));

    private static NpgsqlCommand Cmd(NpgsqlConnection conn, NpgsqlTransaction? tx, string sql, params (string Name, object Value)[] args)
    {
        var cmd = new NpgsqlCommand(sql, conn) { Transaction = tx };
        foreach (var (name, value) in args)
            cmd.Parameters.AddWithValue(name, value);
        return cmd;
    }
}
