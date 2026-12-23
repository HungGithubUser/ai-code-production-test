using Npgsql;

namespace BookingService;

public sealed record EventDetails(Guid Id, string Name, int Capacity, int PriceCents, int SeatsBooked);

public enum BookingStatus
{
    /// <summary>Seat is held; the outcome of the payment is not yet known.</summary>
    Pending,

    /// <summary>Paid. The seat is taken.</summary>
    Confirmed,

    /// <summary>The card was declined. No seat, no money.</summary>
    Declined,

    /// <summary>Given up on. No seat; any charge made for it must be refunded.</summary>
    Expired,
}

public sealed record Booking(Guid Id, Guid EventId, string CustomerId, int AmountCents, BookingStatus Status);

public enum ReserveOutcome { Reserved, EventNotFound, SoldOut }

public sealed record Reservation(ReserveOutcome Outcome, Booking? Booking = null);

public sealed record RefundCheck(Guid BookingId, DateTime DueAt);

/// <summary>
/// All database access. A seat is occupied by every booking that is pending or confirmed.
/// Every status change is a single conditional statement, so concurrent requests, the
/// background sweeper and multiple service instances cannot overwrite each other.
/// </summary>
public sealed class BookingStore(NpgsqlDataSource db)
{
    private const string Schema = """
        SELECT pg_advisory_xact_lock(727274001);

        CREATE TABLE IF NOT EXISTS events (
            id          uuid    PRIMARY KEY,
            name        text    NOT NULL,
            capacity    integer NOT NULL CHECK (capacity >= 0),
            price_cents integer NOT NULL CHECK (price_cents >= 0)
        );

        CREATE TABLE IF NOT EXISTS bookings (
            id              uuid        PRIMARY KEY,
            event_id        uuid        NOT NULL REFERENCES events (id),
            customer_id     text        NOT NULL,
            idempotency_key text        NOT NULL,
            amount_cents    integer     NOT NULL,
            status          text        NOT NULL CHECK (status IN ('pending', 'confirmed', 'declined', 'expired')),
            charge_id       text        NULL,
            last_attempt_at timestamptz NOT NULL,
            expired_at      timestamptz NULL,
            next_check_at   timestamptz NULL
        );

        CREATE UNIQUE INDEX IF NOT EXISTS bookings_idempotency
            ON bookings (event_id, customer_id, idempotency_key) WHERE status <> 'expired';
        CREATE INDEX IF NOT EXISTS bookings_seats
            ON bookings (event_id) WHERE status IN ('pending', 'confirmed');
        CREATE INDEX IF NOT EXISTS bookings_pending
            ON bookings (last_attempt_at) WHERE status = 'pending';
        CREATE INDEX IF NOT EXISTS bookings_refund_checks
            ON bookings (next_check_at) WHERE status = 'expired' AND next_check_at IS NOT NULL;
        """;

    public async Task InitializeAsync()
    {
        // The advisory lock is held until commit, so instances starting together don't race.
        await using var connection = await db.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using var command = new NpgsqlCommand(Schema, connection, transaction);
        await command.ExecuteNonQueryAsync();
        await transaction.CommitAsync();
    }

    public async Task<Guid> CreateEventAsync(string name, int capacity, int priceCents)
    {
        var id = Guid.NewGuid();
        await using var command = db.CreateCommand(
            "INSERT INTO events (id, name, capacity, price_cents) VALUES ($1, $2, $3, $4)");
        Bind(command, id, name, capacity, priceCents);
        await command.ExecuteNonQueryAsync();
        return id;
    }

    public async Task<EventDetails?> GetEventAsync(Guid id)
    {
        await using var command = db.CreateCommand("""
            SELECT name, capacity, price_cents,
                   (SELECT count(*)::int FROM bookings WHERE event_id = events.id AND status = 'confirmed')
            FROM events WHERE id = $1
            """);
        Bind(command, id);
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync()
            ? new EventDetails(id, reader.GetString(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetInt32(3))
            : null;
    }

    /// <summary>
    /// Returns the existing booking for this idempotency key, or holds a free seat with a
    /// new pending booking. The lock on the event row serializes reservations per event,
    /// which prevents both overselling and duplicate bookings.
    /// </summary>
    public async Task<Reservation> ReserveAsync(Guid eventId, string customerId, string idempotencyKey)
    {
        await using var connection = await db.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();

        NpgsqlCommand Command(string sql, params object[] values)
        {
            var command = new NpgsqlCommand(sql, connection, transaction);
            Bind(command, values);
            return command;
        }

        int capacity, priceCents;
        await using (var lockEvent = Command(
            "SELECT capacity, price_cents FROM events WHERE id = $1 FOR UPDATE", eventId))
        await using (var reader = await lockEvent.ExecuteReaderAsync())
        {
            if (!await reader.ReadAsync())
                return new Reservation(ReserveOutcome.EventNotFound);
            capacity = reader.GetInt32(0);
            priceCents = reader.GetInt32(1);
        }

        // Touching last_attempt_at stops the sweeper from expiring a booking that is being retried.
        Booking? existing = null;
        await using (var find = Command("""
            UPDATE bookings SET last_attempt_at = clock_timestamp()
            WHERE event_id = $1 AND customer_id = $2 AND idempotency_key = $3 AND status <> 'expired'
            RETURNING id, amount_cents, status
            """, eventId, customerId, idempotencyKey))
        await using (var reader = await find.ExecuteReaderAsync())
        {
            if (await reader.ReadAsync())
            {
                existing = new Booking(
                    reader.GetGuid(0), eventId, customerId, reader.GetInt32(1),
                    Enum.Parse<BookingStatus>(reader.GetString(2), ignoreCase: true));
            }
        }

        if (existing is not null)
        {
            await transaction.CommitAsync();
            return new Reservation(ReserveOutcome.Reserved, existing);
        }

        await using (var count = Command(
            "SELECT count(*) FROM bookings WHERE event_id = $1 AND status IN ('pending', 'confirmed')", eventId))
        {
            if ((long)(await count.ExecuteScalarAsync())! >= capacity)
                return new Reservation(ReserveOutcome.SoldOut);
        }

        var booking = new Booking(Guid.NewGuid(), eventId, customerId, priceCents, BookingStatus.Pending);
        await using (var insert = Command("""
            INSERT INTO bookings (id, event_id, customer_id, idempotency_key, amount_cents, status, last_attempt_at)
            VALUES ($1, $2, $3, $4, $5, 'pending', clock_timestamp())
            """, booking.Id, eventId, customerId, idempotencyKey, priceCents))
        {
            await insert.ExecuteNonQueryAsync();
        }

        await transaction.CommitAsync();
        return new Reservation(ReserveOutcome.Reserved, booking);
    }

    /// <summary>Returns true if the booking is confirmed after this call.</summary>
    public async Task<bool> TryConfirmAsync(Guid bookingId, string? chargeId)
    {
        await using var update = db.CreateCommand(
            "UPDATE bookings SET status = 'confirmed', charge_id = $2 WHERE id = $1 AND status = 'pending'");
        Bind(update, bookingId, (object?)chargeId ?? DBNull.Value);
        return await update.ExecuteNonQueryAsync() == 1 || await IsConfirmedAsync(bookingId);
    }

    /// <summary>Returns false if the booking turns out to be confirmed, so the decline must be ignored.</summary>
    public async Task<bool> TryDeclineAsync(Guid bookingId)
    {
        await using var update = db.CreateCommand(
            "UPDATE bookings SET status = 'declined' WHERE id = $1 AND status = 'pending'");
        Bind(update, bookingId);
        return await update.ExecuteNonQueryAsync() == 1 || !await IsConfirmedAsync(bookingId);
    }

    private async Task<bool> IsConfirmedAsync(Guid bookingId)
    {
        await using var command = db.CreateCommand(
            "SELECT EXISTS (SELECT 1 FROM bookings WHERE id = $1 AND status = 'confirmed')");
        Bind(command, bookingId);
        return (bool)(await command.ExecuteScalarAsync())!;
    }

    /// <summary>Marks a charge that could not be turned into a booking for refunding.</summary>
    public async Task ScheduleRefundAsync(Guid bookingId)
    {
        await using var command = db.CreateCommand("""
            UPDATE bookings
            SET status = 'expired', expired_at = clock_timestamp(), next_check_at = clock_timestamp()
            WHERE id = $1 AND status <> 'confirmed'
            """);
        Bind(command, bookingId);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>Releases the seats of pending bookings that nobody has worked on for a while.</summary>
    public async Task<int> ExpireStaleAsync(TimeSpan olderThan, CancellationToken cancellationToken)
    {
        await using var command = db.CreateCommand("""
            UPDATE bookings
            SET status = 'expired', expired_at = clock_timestamp(), next_check_at = clock_timestamp()
            WHERE status = 'pending' AND last_attempt_at < clock_timestamp() - $1
            """);
        Bind(command, olderThan);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<List<RefundCheck>> GetDueRefundChecksAsync(CancellationToken cancellationToken)
    {
        await using var command = db.CreateCommand("""
            SELECT id, next_check_at FROM bookings
            WHERE status = 'expired' AND next_check_at <= clock_timestamp()
            ORDER BY next_check_at LIMIT 100
            """);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var checks = new List<RefundCheck>();
        while (await reader.ReadAsync(cancellationToken))
            checks.Add(new RefundCheck(reader.GetGuid(0), reader.GetDateTime(1)));
        return checks;
    }

    /// <summary>
    /// Checks again later, because a charge can appear at the provider after we gave up.
    /// The interval grows with age, and checking stops after a day.
    /// </summary>
    public async Task CompleteRefundCheckAsync(RefundCheck check, CancellationToken cancellationToken)
    {
        await using var command = db.CreateCommand("""
            UPDATE bookings SET next_check_at = CASE
                WHEN clock_timestamp() - expired_at > interval '24 hours' THEN NULL
                ELSE clock_timestamp()
                     + LEAST(GREATEST(clock_timestamp() - expired_at, interval '10 seconds'), interval '10 minutes')
            END
            WHERE id = $1 AND next_check_at = $2
            """);
        Bind(command, check.BookingId, check.DueAt);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task PostponeRefundCheckAsync(RefundCheck check, CancellationToken cancellationToken)
    {
        await using var command = db.CreateCommand("""
            UPDATE bookings SET next_check_at = clock_timestamp() + interval '30 seconds'
            WHERE id = $1 AND next_check_at = $2
            """);
        Bind(command, check.BookingId, check.DueAt);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static void Bind(NpgsqlCommand command, params object[] values)
    {
        foreach (var value in values)
            command.Parameters.Add(new NpgsqlParameter { Value = value });
    }
}
