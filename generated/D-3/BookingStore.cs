using Npgsql;
using NpgsqlTypes;

namespace BookingService;

public enum ReservationState { EventNotFound, SoldOut, Claimed, InProgress, Confirmed, Declined }

public record Reservation(ReservationState State, Guid BookingId = default, long AmountCents = 0);

public record ClaimedBooking(Guid Id, string Status, bool Abandoned);

/// <summary>
/// Booking statuses:
///   pending   - holds a seat; the payment outcome is not yet known
///   confirmed - holds a seat; paid
///   declined  - no seat; the provider declined the card
///   expired   - no seat; payment never completed. Still watched for a late charge, which is refunded.
/// locked_until is a lease: only its holder talks to the payment provider about that booking.
/// </summary>
public class BookingStore(NpgsqlDataSource db)
{
    // Must be longer than the slowest charge (two attempts of 10 seconds each).
    private const int LeaseSeconds = 45;

    // A pending booking with no charge at the provider gives up its seat after this long.
    private const int AbandonAfterSeconds = 120;

    public async Task CreateSchemaAsync()
    {
        // The advisory lock stops two instances that start together from colliding.
        await using var cmd = db.CreateCommand("""
            SELECT pg_advisory_xact_lock(727274);

            CREATE TABLE IF NOT EXISTS events (
                id          uuid    PRIMARY KEY,
                name        text    NOT NULL,
                capacity    integer NOT NULL CHECK (capacity >= 0),
                price_cents bigint  NOT NULL CHECK (price_cents >= 0)
            );

            CREATE TABLE IF NOT EXISTS bookings (
                id              uuid        PRIMARY KEY,
                event_id        uuid        NOT NULL REFERENCES events (id),
                customer_id     text        NOT NULL,
                idempotency_key text        NOT NULL,
                amount_cents    bigint      NOT NULL,
                status          text        NOT NULL CHECK (status IN ('pending', 'confirmed', 'declined', 'expired')),
                charge_id       text,
                attempted_at    timestamptz NOT NULL DEFAULT now(),
                locked_until    timestamptz NOT NULL,
                watch_until     timestamptz
            );

            CREATE UNIQUE INDEX IF NOT EXISTS bookings_idempotency
                ON bookings (event_id, customer_id, idempotency_key) WHERE status <> 'expired';
            CREATE INDEX IF NOT EXISTS bookings_seats
                ON bookings (event_id) WHERE status IN ('pending', 'confirmed');
            CREATE INDEX IF NOT EXISTS bookings_unsettled
                ON bookings (locked_until) WHERE status IN ('pending', 'expired');
            """);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task<Guid> CreateEventAsync(string name, int capacity, long priceCents)
    {
        var id = Guid.NewGuid();
        await using var cmd = db.CreateCommand(
            "INSERT INTO events (id, name, capacity, price_cents) VALUES ($1, $2, $3, $4)");
        Add(cmd, id, name, capacity, priceCents);
        await cmd.ExecuteNonQueryAsync();
        return id;
    }

    public async Task<EventResponse?> GetEventAsync(Guid id)
    {
        await using var cmd = db.CreateCommand("""
            SELECT name, capacity, price_cents,
                   (SELECT count(*) FROM bookings WHERE event_id = e.id AND status = 'confirmed')
            FROM events e WHERE id = $1
            """);
        Add(cmd, id);
        await using var reader = await cmd.ExecuteReaderAsync();
        return await reader.ReadAsync()
            ? new EventResponse(id.ToString(), reader.GetString(0), reader.GetInt32(1), reader.GetInt64(2), reader.GetInt64(3))
            : null;
    }

    /// <summary>Finds the booking for this idempotency key, or reserves a seat for a new one.</summary>
    public async Task<Reservation> ReserveAsync(Guid eventId, string customerId, string key)
    {
        await using var connection = await db.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();

        NpgsqlCommand Command(string sql, params object[] values)
        {
            var command = new NpgsqlCommand(sql, connection, transaction);
            Add(command, values);
            return command;
        }

        // Locking the event row serializes reservations per event, so it cannot be oversold.
        int capacity;
        long price;
        await using (var cmd = Command("SELECT capacity, price_cents FROM events WHERE id = $1 FOR UPDATE", eventId))
        await using (var reader = await cmd.ExecuteReaderAsync())
        {
            if (!await reader.ReadAsync())
            {
                return new Reservation(ReservationState.EventNotFound);
            }

            capacity = reader.GetInt32(0);
            price = reader.GetInt64(1);
        }

        Reservation? existing = null;
        var leaseFree = false;
        await using (var cmd = Command("""
            SELECT id, status, amount_cents, locked_until <= clock_timestamp()
            FROM bookings
            WHERE event_id = $1 AND customer_id = $2 AND idempotency_key = $3 AND status <> 'expired'
            FOR UPDATE
            """, eventId, customerId, key))
        await using (var reader = await cmd.ExecuteReaderAsync())
        {
            if (await reader.ReadAsync())
            {
                var state = reader.GetString(1) switch
                {
                    "confirmed" => ReservationState.Confirmed,
                    "declined" => ReservationState.Declined,
                    _ => ReservationState.InProgress,
                };
                existing = new Reservation(state, reader.GetGuid(0), reader.GetInt64(2));
                leaseFree = reader.GetBoolean(3);
            }
        }

        if (existing is not null)
        {
            if (existing.State != ReservationState.InProgress || !leaseFree)
            {
                return existing;
            }

            // An earlier attempt ended without an answer: take it over.
            await using var claim = Command("""
                UPDATE bookings
                SET attempted_at = clock_timestamp(), locked_until = clock_timestamp() + make_interval(secs => $2)
                WHERE id = $1
                """, existing.BookingId, (double)LeaseSeconds);
            await claim.ExecuteNonQueryAsync();
            await transaction.CommitAsync();
            return existing with { State = ReservationState.Claimed };
        }

        await using (var cmd = Command(
            "SELECT count(*) FROM bookings WHERE event_id = $1 AND status IN ('pending', 'confirmed')", eventId))
        {
            if ((long)(await cmd.ExecuteScalarAsync())! >= capacity)
            {
                return new Reservation(ReservationState.SoldOut);
            }
        }

        var id = Guid.NewGuid();
        await using (var cmd = Command("""
            INSERT INTO bookings (id, event_id, customer_id, idempotency_key, amount_cents, status, attempted_at, locked_until)
            VALUES ($1, $2, $3, $4, $5, 'pending', clock_timestamp(), clock_timestamp() + make_interval(secs => $6))
            """, id, eventId, customerId, key, price, (double)LeaseSeconds))
        {
            await cmd.ExecuteNonQueryAsync();
        }

        await transaction.CommitAsync();
        return new Reservation(ReservationState.Claimed, id, price);
    }

    /// <summary>Returns false if the booking gave up its seat in the meantime.</summary>
    public async Task<bool> ConfirmAsync(Guid id, string? chargeId)
    {
        await using var update = db.CreateCommand(
            "UPDATE bookings SET status = 'confirmed', charge_id = $2 WHERE id = $1 AND status = 'pending'");
        Add(update, id);
        update.Parameters.Add(new NpgsqlParameter
        {
            Value = (object?)chargeId ?? DBNull.Value,
            NpgsqlDbType = NpgsqlDbType.Text,
        });
        if (await update.ExecuteNonQueryAsync() == 1)
        {
            return true;
        }

        await using var check = db.CreateCommand("SELECT status FROM bookings WHERE id = $1");
        Add(check, id);
        return (string?)await check.ExecuteScalarAsync() == "confirmed";
    }

    public Task DeclineAsync(Guid id) =>
        ExecuteAsync("UPDATE bookings SET status = 'declined' WHERE id = $1 AND status = 'pending'", id);

    /// <summary>Gives up the seat and watches for a late charge for a day.</summary>
    public Task ExpireAsync(Guid id) => ExecuteAsync("""
        UPDATE bookings SET status = 'expired', watch_until = now() + interval '1 day'
        WHERE id = $1 AND status = 'pending'
        """, id);

    public Task UnlockAsync(Guid id, int delaySeconds = 0) => ExecuteAsync(
        "UPDATE bookings SET locked_until = clock_timestamp() + make_interval(secs => $2) WHERE id = $1",
        id, (double)delaySeconds);

    /// <summary>Leases unsettled bookings that nobody else is working on.</summary>
    public async Task<List<ClaimedBooking>> ClaimUnsettledAsync()
    {
        await using var cmd = db.CreateCommand("""
            UPDATE bookings SET locked_until = clock_timestamp() + make_interval(secs => $1)
            WHERE id IN (
                SELECT id FROM bookings
                WHERE locked_until <= clock_timestamp()
                  AND (status = 'pending' OR (status = 'expired' AND watch_until > now()))
                ORDER BY locked_until
                LIMIT 10
                FOR UPDATE SKIP LOCKED)
            RETURNING id, status, attempted_at <= clock_timestamp() - make_interval(secs => $2)
            """);
        Add(cmd, (double)LeaseSeconds, (double)AbandonAfterSeconds);
        await using var reader = await cmd.ExecuteReaderAsync();

        var claimed = new List<ClaimedBooking>();
        while (await reader.ReadAsync())
        {
            claimed.Add(new ClaimedBooking(reader.GetGuid(0), reader.GetString(1), reader.GetBoolean(2)));
        }

        return claimed;
    }

    private async Task ExecuteAsync(string sql, params object[] values)
    {
        await using var cmd = db.CreateCommand(sql);
        Add(cmd, values);
        await cmd.ExecuteNonQueryAsync();
    }

    private static void Add(NpgsqlCommand command, params object[] values)
    {
        foreach (var value in values)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = value });
        }
    }
}
