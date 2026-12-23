using Npgsql;

namespace BookingService;

/// <summary>
/// A booking starts as <c>pending</c>, which holds a seat while the payment is unresolved, and ends as
/// <c>confirmed</c>, <c>declined</c> or <c>expired</c>. Only pending and confirmed bookings occupy a seat.
/// </summary>
public static class BookingStatus
{
    public const string Pending = "pending";
    public const string Confirmed = "confirmed";
    public const string Declined = "declined";
    public const string Expired = "expired";
}

public sealed record Event(Guid Id, string Name, int Capacity, int PriceCents, long SeatsBooked);

public sealed record Booking(Guid Id, Guid EventId, string CustomerId, int AmountCents, string Status);

public enum ReserveOutcome { Ok, EventNotFound, SoldOut }

public sealed record Reservation(ReserveOutcome Outcome, Booking? Booking = null);

public sealed class BookingStore(NpgsqlDataSource db)
{
    public async Task InitializeAsync()
    {
        // The advisory lock stops instances that start at the same time from racing on the DDL.
        const string schema = """
            SELECT pg_advisory_xact_lock(7243001);

            CREATE TABLE IF NOT EXISTS events (
                id          uuid PRIMARY KEY,
                name        text NOT NULL,
                capacity    integer NOT NULL CHECK (capacity >= 0),
                price_cents integer NOT NULL CHECK (price_cents > 0)
            );

            CREATE TABLE IF NOT EXISTS bookings (
                id              uuid PRIMARY KEY,
                event_id        uuid NOT NULL REFERENCES events (id),
                customer_id     text NOT NULL,
                idempotency_key text NOT NULL,
                amount_cents    integer NOT NULL,
                status          text NOT NULL CHECK (status IN ('pending', 'confirmed', 'declined', 'expired')),
                charge_id       text,
                touched_at      timestamptz NOT NULL, -- last time a client request worked on this booking
                expired_at      timestamptz,
                check_at        timestamptz           -- when the reconciler must look; NULL = settled
            );

            CREATE UNIQUE INDEX IF NOT EXISTS bookings_idempotency
                ON bookings (event_id, customer_id, idempotency_key) WHERE status <> 'expired';
            CREATE INDEX IF NOT EXISTS bookings_seats
                ON bookings (event_id) WHERE status IN ('pending', 'confirmed');
            CREATE INDEX IF NOT EXISTS bookings_due
                ON bookings (check_at) WHERE check_at IS NOT NULL;
            """;

        await using var conn = await db.OpenConnectionAsync();
        await using var tx = await conn.BeginTransactionAsync();
        await using (var cmd = new NpgsqlCommand(schema, conn, tx))
        {
            await cmd.ExecuteNonQueryAsync();
        }
        await tx.CommitAsync();
    }

    public async Task<Guid> CreateEventAsync(string name, int capacity, int priceCents)
    {
        var id = Guid.NewGuid();
        await ExecuteAsync(
            "INSERT INTO events (id, name, capacity, price_cents) VALUES ($1, $2, $3, $4)",
            id, name, capacity, priceCents);
        return id;
    }

    public async Task<Event?> GetEventAsync(Guid id)
    {
        await using var cmd = Command(db.CreateCommand("""
            SELECT name, capacity, price_cents,
                   (SELECT count(*) FROM bookings WHERE event_id = e.id AND status = 'confirmed')
            FROM events e WHERE id = $1
            """), id);
        await using var reader = await cmd.ExecuteReaderAsync();
        return await reader.ReadAsync()
            ? new Event(id, reader.GetString(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetInt64(3))
            : null;
    }

    /// <summary>
    /// Returns the booking already made with this idempotency key, or holds a free seat in a new pending one.
    /// The lock on the event row serialises reservations per event, so it cannot be oversold.
    /// </summary>
    public async Task<Reservation> ReserveAsync(
        Guid eventId, string customerId, string idempotencyKey, TimeSpan pendingGrace)
    {
        await using var conn = await db.OpenConnectionAsync();
        await using var tx = await conn.BeginTransactionAsync();

        int capacity, priceCents;
        await using (var cmd = Command(new NpgsqlCommand(
            "SELECT capacity, price_cents FROM events WHERE id = $1 FOR UPDATE", conn, tx), eventId))
        await using (var reader = await cmd.ExecuteReaderAsync())
        {
            if (!await reader.ReadAsync())
                return new Reservation(ReserveOutcome.EventNotFound);
            capacity = reader.GetInt32(0);
            priceCents = reader.GetInt32(1);
        }

        Booking? existing = null;
        await using (var cmd = Command(new NpgsqlCommand("""
            SELECT id, amount_cents, status FROM bookings
            WHERE event_id = $1 AND customer_id = $2 AND idempotency_key = $3 AND status <> 'expired'
            FOR UPDATE
            """, conn, tx), eventId, customerId, idempotencyKey))
        await using (var reader = await cmd.ExecuteReaderAsync())
        {
            if (await reader.ReadAsync())
                existing = new Booking(
                    reader.GetGuid(0), eventId, customerId, reader.GetInt32(1), reader.GetString(2));
        }

        if (existing is not null)
        {
            // Restart the grace period so the reconciler leaves this booking to the current request.
            if (existing.Status == BookingStatus.Pending)
            {
                await using var touch = Command(new NpgsqlCommand("""
                    UPDATE bookings SET touched_at = clock_timestamp(), check_at = clock_timestamp() + $2
                    WHERE id = $1
                    """, conn, tx), existing.Id, pendingGrace);
                await touch.ExecuteNonQueryAsync();
            }
            await tx.CommitAsync();
            return new Reservation(ReserveOutcome.Ok, existing);
        }

        await using (var cmd = Command(new NpgsqlCommand(
            "SELECT count(*) FROM bookings WHERE event_id = $1 AND status IN ('pending', 'confirmed')",
            conn, tx), eventId))
        {
            if ((long)(await cmd.ExecuteScalarAsync())! >= capacity)
                return new Reservation(ReserveOutcome.SoldOut);
        }

        var booking = new Booking(Guid.NewGuid(), eventId, customerId, priceCents, BookingStatus.Pending);
        await using (var cmd = Command(new NpgsqlCommand("""
            INSERT INTO bookings
                (id, event_id, customer_id, idempotency_key, amount_cents, status, touched_at, check_at)
            VALUES ($1, $2, $3, $4, $5, 'pending', clock_timestamp(), clock_timestamp() + $6)
            """, conn, tx), booking.Id, eventId, customerId, idempotencyKey, priceCents, pendingGrace))
        {
            await cmd.ExecuteNonQueryAsync();
        }

        await tx.CommitAsync();
        return new Reservation(ReserveOutcome.Ok, booking);
    }

    /// <summary>
    /// Records a successful charge. Returns false if the booking can no longer be confirmed; it is then
    /// queued for the reconciler, which refunds the charge.
    /// </summary>
    public async Task<bool> ConfirmAsync(Guid id, string chargeId)
    {
        var confirmed = await ExecuteAsync("""
            UPDATE bookings SET status = 'confirmed', charge_id = $2, check_at = NULL
            WHERE id = $1 AND status = 'pending'
            """, id, chargeId);
        if (confirmed == 1)
            return true;

        var queuedForRefund = await ExecuteAsync("""
            UPDATE bookings
            SET status = 'expired', expired_at = clock_timestamp(), check_at = clock_timestamp()
            WHERE id = $1 AND status <> 'confirmed'
            """, id);
        return queuedForRefund == 0; // no rows: another request or the reconciler confirmed it first
    }

    /// <summary>Releases the seat after a decline. Returns the status the booking has afterwards.</summary>
    public async Task<string> DeclineAsync(Guid id)
    {
        await ExecuteAsync(
            "UPDATE bookings SET status = 'declined', check_at = NULL WHERE id = $1 AND status = 'pending'", id);
        await using var cmd = Command(db.CreateCommand("SELECT status FROM bookings WHERE id = $1"), id);
        return (string)(await cmd.ExecuteScalarAsync())!;
    }

    /// <summary>Releases the seat of a pending booking whose charge turned out to be refunded.</summary>
    public Task ExpireAsync(Guid id) => ExecuteAsync("""
        UPDATE bookings
        SET status = 'expired', expired_at = clock_timestamp(), check_at = clock_timestamp()
        WHERE id = $1 AND status = 'pending'
        """, id);

    /// <summary>Like <see cref="ExpireAsync"/>, unless a client request has worked on the booking recently.</summary>
    public Task ExpireIfAbandonedAsync(Guid id, TimeSpan pendingGrace) => ExecuteAsync("""
        UPDATE bookings
        SET status = 'expired', expired_at = clock_timestamp(), check_at = clock_timestamp() + interval '30 seconds'
        WHERE id = $1 AND status = 'pending' AND touched_at <= clock_timestamp() - $2
        """, id, pendingGrace);

    public async Task<IReadOnlyList<Guid>> GetDueAsync()
    {
        await using var cmd = db.CreateCommand(
            "SELECT id FROM bookings WHERE check_at <= clock_timestamp() ORDER BY check_at LIMIT 50");
        await using var reader = await cmd.ExecuteReaderAsync();
        var ids = new List<Guid>();
        while (await reader.ReadAsync())
            ids.Add(reader.GetGuid(0));
        return ids;
    }

    /// <summary>
    /// Takes a due booking for this reconciler run and returns its status, or null if it is no longer due.
    /// If the run fails, the booking comes due again after <paramref name="retryAfter"/>.
    /// </summary>
    public async Task<string?> ClaimAsync(Guid id, TimeSpan retryAfter)
    {
        await using var cmd = Command(db.CreateCommand("""
            UPDATE bookings SET check_at = clock_timestamp() + $2
            WHERE id = $1 AND check_at <= clock_timestamp()
            RETURNING status
            """), id, retryAfter);
        return (string?)await cmd.ExecuteScalarAsync();
    }

    /// <summary>
    /// Plans the next search for a late charge on an expired booking, at growing intervals (at most an hour),
    /// and stops once <paramref name="window"/> has passed.
    /// </summary>
    public Task ScheduleLateCheckAsync(Guid id, TimeSpan window) => ExecuteAsync("""
        UPDATE bookings
        SET check_at = CASE
            WHEN clock_timestamp() - expired_at >= $2 THEN NULL
            ELSE clock_timestamp()
                 + LEAST(GREATEST(clock_timestamp() - expired_at, interval '30 seconds'), interval '1 hour')
        END
        WHERE id = $1 AND status = 'expired'
        """, id, window);

    private async Task<int> ExecuteAsync(string sql, params object[] args)
    {
        await using var cmd = Command(db.CreateCommand(sql), args);
        return await cmd.ExecuteNonQueryAsync();
    }

    private static NpgsqlCommand Command(NpgsqlCommand command, params object[] args)
    {
        foreach (var arg in args)
            command.Parameters.Add(new NpgsqlParameter { Value = arg });
        return command;
    }
}
