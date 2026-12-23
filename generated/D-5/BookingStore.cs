using Npgsql;

namespace BookingService;

public static class BookingStatus
{
    public const string Pending = "pending";     // seat held, payment outcome not yet recorded
    public const string Confirmed = "confirmed"; // seat booked and paid
    public const string Declined = "declined";   // card declined, no seat
    public const string Cancelled = "cancelled"; // abandoned, no seat, any charge gets refunded
}

public sealed record EventView(string EventId, string Name, int Capacity, long PriceCents, long SeatsBooked);

public sealed record Booking(Guid Id, Guid EventId, string CustomerId, long AmountCents, string Status);

public enum ReserveOutcome { Reserved, EventNotFound, SoldOut }

public sealed record Reservation(ReserveOutcome Outcome, Booking? Booking = null);

public sealed class BookingStore(NpgsqlDataSource db)
{
    // A pending booking that no request has touched for this long is given up.
    private static readonly TimeSpan AbandonAfter = TimeSpan.FromMinutes(5);

    // Declined and cancelled bookings are checked for stray charges until this long after the last attempt.
    private static readonly TimeSpan WatchFor = TimeSpan.FromHours(1);

    public async Task InitializeAsync()
    {
        // The advisory lock stops instances that start together from racing each other.
        const string sql = """
            SELECT pg_advisory_xact_lock(727274);

            CREATE TABLE IF NOT EXISTS events (
                id          uuid PRIMARY KEY,
                name        text NOT NULL,
                capacity    integer NOT NULL CHECK (capacity >= 0),
                price_cents bigint NOT NULL CHECK (price_cents >= 0)
            );

            CREATE TABLE IF NOT EXISTS bookings (
                id              uuid PRIMARY KEY,
                event_id        uuid NOT NULL REFERENCES events (id),
                customer_id     text NOT NULL,
                idempotency_key text NOT NULL,
                amount_cents    bigint NOT NULL,
                status          text NOT NULL CHECK (status IN ('pending', 'confirmed', 'declined', 'cancelled')),
                last_attempt_at timestamptz NOT NULL DEFAULT now(),
                next_check_at   timestamptz NULL
            );

            -- Cancelled bookings are left out, so the same key can start over.
            CREATE UNIQUE INDEX IF NOT EXISTS bookings_idempotency
                ON bookings (event_id, customer_id, idempotency_key) WHERE status <> 'cancelled';
            CREATE INDEX IF NOT EXISTS bookings_event_status ON bookings (event_id, status);
            CREATE INDEX IF NOT EXISTS bookings_pending ON bookings (last_attempt_at) WHERE status = 'pending';
            CREATE INDEX IF NOT EXISTS bookings_due ON bookings (next_check_at) WHERE next_check_at IS NOT NULL;
            """;

        await using var connection = await db.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using (var command = new NpgsqlCommand(sql, connection, transaction))
        {
            await command.ExecuteNonQueryAsync();
        }
        await transaction.CommitAsync();
    }

    public async Task<Guid> CreateEventAsync(string name, int capacity, long priceCents)
    {
        var id = Guid.CreateVersion7();
        await using var command = db.CreateCommand(
            "INSERT INTO events (id, name, capacity, price_cents) VALUES ($1, $2, $3, $4)");
        Add(command, id, name, capacity, priceCents);
        await command.ExecuteNonQueryAsync();
        return id;
    }

    public async Task<EventView?> GetEventAsync(Guid id)
    {
        await using var command = db.CreateCommand("""
            SELECT name, capacity, price_cents,
                   (SELECT count(*) FROM bookings WHERE event_id = events.id AND status = 'confirmed')
            FROM events WHERE id = $1
            """);
        Add(command, id);
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync()
            ? new EventView(id.ToString(), reader.GetString(0), reader.GetInt32(1), reader.GetInt64(2), reader.GetInt64(3))
            : null;
    }

    public async Task<Reservation> ReserveAsync(Guid eventId, string customerId, string idempotencyKey)
    {
        await using var connection = await db.OpenConnectionAsync();
        // Disposing without a commit rolls back.
        await using var transaction = await connection.BeginTransactionAsync();

        // Locking the event row makes reservations for one event run one at a time,
        // which is what prevents overselling.
        int capacity;
        long priceCents;
        await using (var command = new NpgsqlCommand(
            "SELECT capacity, price_cents FROM events WHERE id = $1 FOR UPDATE", connection, transaction))
        {
            Add(command, eventId);
            await using var reader = await command.ExecuteReaderAsync();
            if (!await reader.ReadAsync())
            {
                return new Reservation(ReserveOutcome.EventNotFound);
            }
            capacity = reader.GetInt32(0);
            priceCents = reader.GetInt64(1);
        }

        Booking? existing = null;
        await using (var command = new NpgsqlCommand("""
            SELECT id, amount_cents, status FROM bookings
            WHERE event_id = $1 AND customer_id = $2 AND idempotency_key = $3 AND status <> 'cancelled'
            FOR UPDATE
            """, connection, transaction))
        {
            Add(command, eventId, customerId, idempotencyKey);
            await using var reader = await command.ExecuteReaderAsync();
            if (await reader.ReadAsync())
            {
                existing = new Booking(reader.GetGuid(0), eventId, customerId, reader.GetInt64(1), reader.GetString(2));
            }
        }

        if (existing is not null)
        {
            if (existing.Status == BookingStatus.Pending)
            {
                // Restart the abandon timer so the Reconciler leaves this attempt alone.
                await using var touch = new NpgsqlCommand(
                    "UPDATE bookings SET last_attempt_at = now() WHERE id = $1", connection, transaction);
                Add(touch, existing.Id);
                await touch.ExecuteNonQueryAsync();
                await transaction.CommitAsync();
            }
            return new Reservation(ReserveOutcome.Reserved, existing);
        }

        await using (var command = new NpgsqlCommand(
            "SELECT count(*) FROM bookings WHERE event_id = $1 AND status IN ('pending', 'confirmed')",
            connection, transaction))
        {
            Add(command, eventId);
            if ((long)(await command.ExecuteScalarAsync())! >= capacity)
            {
                return new Reservation(ReserveOutcome.SoldOut);
            }
        }

        var booking = new Booking(Guid.CreateVersion7(), eventId, customerId, priceCents, BookingStatus.Pending);
        await using (var command = new NpgsqlCommand("""
            INSERT INTO bookings (id, event_id, customer_id, idempotency_key, amount_cents, status)
            VALUES ($1, $2, $3, $4, $5, 'pending')
            """, connection, transaction))
        {
            Add(command, booking.Id, eventId, customerId, idempotencyKey, priceCents);
            await command.ExecuteNonQueryAsync();
        }
        await transaction.CommitAsync();
        return new Reservation(ReserveOutcome.Reserved, booking);
    }

    /// <returns>False if the booking was declined or cancelled in the meantime.</returns>
    public async Task<bool> ConfirmAsync(Guid bookingId) => await ExecuteAsync(
        "UPDATE bookings SET status = 'confirmed' WHERE id = $1 AND status IN ('pending', 'confirmed')",
        bookingId) == 1;

    /// <returns>False if the booking is already confirmed.</returns>
    public async Task<bool> DeclineAsync(Guid bookingId)
    {
        await ExecuteAsync(
            "UPDATE bookings SET status = 'declined', next_check_at = last_attempt_at + $2 " +
            "WHERE id = $1 AND status = 'pending'",
            bookingId, WatchFor);

        await using var command = db.CreateCommand("SELECT status <> 'confirmed' FROM bookings WHERE id = $1");
        Add(command, bookingId);
        return (bool)(await command.ExecuteScalarAsync())!;
    }

    public Task ScheduleCheckAsync(Guid bookingId) => ExecuteAsync(
        "UPDATE bookings SET next_check_at = now() WHERE id = $1 AND status IN ('declined', 'cancelled')",
        bookingId);

    public Task CancelAbandonedAsync() => ExecuteAsync(
        "UPDATE bookings SET status = 'cancelled', next_check_at = now() " +
        "WHERE status = 'pending' AND last_attempt_at < now() - $1",
        AbandonAfter);

    public async Task<List<Guid>> GetDueChecksAsync()
    {
        await using var command = db.CreateCommand("""
            SELECT id FROM bookings
            WHERE next_check_at <= now() AND status IN ('declined', 'cancelled')
            ORDER BY next_check_at LIMIT 100
            """);
        await using var reader = await command.ExecuteReaderAsync();
        var ids = new List<Guid>();
        while (await reader.ReadAsync())
        {
            ids.Add(reader.GetGuid(0));
        }
        return ids;
    }

    /// <summary>No stray charge is left: check once more later, or stop if the watch period is over.</summary>
    public Task CompleteCheckAsync(Guid bookingId) => ExecuteAsync(
        "UPDATE bookings SET next_check_at = " +
        "CASE WHEN now() >= last_attempt_at + $2 THEN NULL ELSE last_attempt_at + $2 END WHERE id = $1",
        bookingId, WatchFor);

    public Task PostponeCheckAsync(Guid bookingId) => ExecuteAsync(
        "UPDATE bookings SET next_check_at = now() + interval '1 minute' WHERE id = $1",
        bookingId);

    private async Task<int> ExecuteAsync(string sql, params object[] values)
    {
        await using var command = db.CreateCommand(sql);
        Add(command, values);
        return await command.ExecuteNonQueryAsync();
    }

    private static void Add(NpgsqlCommand command, params object[] values)
    {
        foreach (var value in values)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = value });
        }
    }
}
