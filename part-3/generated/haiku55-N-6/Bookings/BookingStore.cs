using Npgsql;

namespace BookingService.Bookings;

/// <summary>SQL for bookings. Methods taking a transaction run inside the caller's transaction.</summary>
public sealed class BookingStore(NpgsqlDataSource dataSource)
{
    private const string BookingSelect =
        "SELECT b.id, b.event_id, b.customer_id, b.idempotency_key, b.status, b.charge_id, e.price_cents, e.capacity " +
        "FROM bookings b JOIN events e ON e.id = b.event_id ";

    // ----- Inside a transaction -----

    /// <summary>Locks the event row. All seat-taking work for one event is serialized on this lock.</summary>
    public async Task<EventRow?> LockEventAsync(NpgsqlTransaction tx, Guid eventId, CancellationToken ct)
    {
        await using var cmd = Command(tx,
            "SELECT capacity, price_cents FROM events WHERE id = @id FOR UPDATE",
            ("id", eventId));
        await using var reader = await cmd.ExecuteReaderAsync(ct);

        return await reader.ReadAsync(ct)
            ? new EventRow(reader.GetInt32(0), reader.GetInt32(1))
            : null;
    }

    public Task<BookingRecord?> FindByKeyForUpdateAsync(NpgsqlTransaction tx, string key, CancellationToken ct) =>
        ReadOneAsync(tx, BookingSelect + "WHERE b.idempotency_key = @value FOR UPDATE OF b", "value", key, ct);

    public Task<BookingRecord?> FindByIdForUpdateAsync(NpgsqlTransaction tx, Guid bookingId, CancellationToken ct) =>
        ReadOneAsync(tx, BookingSelect + "WHERE b.id = @value FOR UPDATE OF b", "value", bookingId, ct);

    /// <summary>Counts seats held by reserved or confirmed bookings, leaving out one booking.</summary>
    public async Task<int> CountHeldSeatsAsync(NpgsqlTransaction tx, Guid eventId, Guid excludingBookingId, CancellationToken ct)
    {
        await using var cmd = Command(tx,
            "SELECT count(*) FROM bookings " +
            "WHERE event_id = @event_id AND status IN ('reserved', 'confirmed') AND id <> @excluded",
            ("event_id", eventId),
            ("excluded", excludingBookingId));

        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct));
    }

    public async Task InsertAsync(NpgsqlTransaction tx, BookingRecord booking, CancellationToken ct)
    {
        await using var cmd = Command(tx,
            "INSERT INTO bookings (id, event_id, customer_id, idempotency_key, status) " +
            "VALUES (@id, @event_id, @customer_id, @key, @status)",
            ("id", booking.Id),
            ("event_id", booking.EventId),
            ("customer_id", booking.CustomerId),
            ("key", booking.IdempotencyKey),
            ("status", booking.Status));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task SetStatusAsync(NpgsqlTransaction tx, Guid bookingId, string status, CancellationToken ct)
    {
        await using var cmd = Command(tx,
            "UPDATE bookings SET status = @status, updated_at = now() WHERE id = @id",
            ("status", status),
            ("id", bookingId));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task SetConfirmedAsync(NpgsqlTransaction tx, Guid bookingId, string chargeId, CancellationToken ct)
    {
        await using var cmd = Command(tx,
            "UPDATE bookings SET status = 'confirmed', charge_id = @charge_id, updated_at = now() WHERE id = @id",
            ("charge_id", chargeId),
            ("id", bookingId));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    // ----- Single statements (autocommit) -----

    /// <summary>Records that a payment attempt is in progress; keeps the reconciler away from it.</summary>
    public Task TouchAsync(Guid bookingId, CancellationToken ct) =>
        ExecuteAsync(
            "UPDATE bookings SET updated_at = now() WHERE id = @id AND status = 'reserved'",
            ct,
            ("id", bookingId));

    public Task MarkDeclinedAsync(Guid bookingId, CancellationToken ct) =>
        ExecuteAsync(
            "UPDATE bookings SET status = 'declined', updated_at = now() WHERE id = @id AND status = 'reserved'",
            ct,
            ("id", bookingId));

    public Task MarkSoldOutAsync(Guid bookingId, CancellationToken ct) =>
        ExecuteAsync(
            "UPDATE bookings SET status = 'sold_out', updated_at = now() WHERE id = @id AND status IN ('reserved', 'abandoned')",
            ct,
            ("id", bookingId));

    /// <summary>
    /// Releases the seat and records the charge that must be refunded. Done before the refund
    /// call, so a failed refund is still found by the reconciler.
    /// </summary>
    public Task MarkPendingRefundAsync(Guid bookingId, string chargeId, CancellationToken ct) =>
        ExecuteAsync(
            "UPDATE bookings SET status = 'abandoned', charge_id = @charge_id, updated_at = now() " +
            "WHERE id = @id AND status IN ('reserved', 'abandoned')",
            ct,
            ("charge_id", chargeId),
            ("id", bookingId));

    /// <summary>
    /// Releases a reserved booking that has no charge. The update checks the age itself, so a
    /// request that touched the booking after the reconciler read it keeps its seat.
    /// </summary>
    public Task AbandonIfStaleAsync(Guid bookingId, int staleSeconds, CancellationToken ct) =>
        ExecuteAsync(
            "UPDATE bookings SET status = 'abandoned', updated_at = now() " +
            "WHERE id = @id AND status = 'reserved' AND updated_at < now() - make_interval(secs => @stale)",
            ct,
            ("id", bookingId),
            ("stale", staleSeconds));

    public async Task<List<BookingRecord>> FindStaleAsync(int staleSeconds, int limit, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand(
            BookingSelect +
            "WHERE (b.status = 'reserved' OR (b.status = 'abandoned' AND b.charge_id IS NOT NULL)) " +
            "AND b.updated_at < now() - make_interval(secs => @stale) " +
            "ORDER BY b.updated_at LIMIT @limit",
            conn);
        cmd.Parameters.AddWithValue("stale", staleSeconds);
        cmd.Parameters.AddWithValue("limit", limit);

        var result = new List<BookingRecord>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            result.Add(ReadBooking(reader));
        }

        return result;
    }

    // ----- Helpers -----

    private static NpgsqlCommand Command(NpgsqlTransaction tx, string sql, params (string Name, object Value)[] parameters)
    {
        var cmd = new NpgsqlCommand(sql, tx.Connection, tx);
        foreach (var (name, value) in parameters)
        {
            cmd.Parameters.AddWithValue(name, value);
        }

        return cmd;
    }

    private async Task ExecuteAsync(string sql, CancellationToken ct, params (string Name, object Value)[] parameters)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var (name, value) in parameters)
        {
            cmd.Parameters.AddWithValue(name, value);
        }

        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task<BookingRecord?> ReadOneAsync(
        NpgsqlTransaction tx, string sql, string name, object value, CancellationToken ct)
    {
        await using var cmd = Command(tx, sql, (name, value));
        await using var reader = await cmd.ExecuteReaderAsync(ct);

        return await reader.ReadAsync(ct) ? ReadBooking(reader) : null;
    }

    private static BookingRecord ReadBooking(NpgsqlDataReader reader) => new(
        reader.GetGuid(0),
        reader.GetGuid(1),
        reader.GetString(2),
        reader.GetString(3),
        reader.GetString(4),
        reader.IsDBNull(5) ? null : reader.GetString(5),
        reader.GetInt32(6),
        reader.GetInt32(7));
}
