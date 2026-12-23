using System.Data;
using Npgsql;

namespace BookingService;

public static class BookingStatus
{
    public const string Pending = "pending";     // seat held, payment outcome not yet known
    public const string Confirmed = "confirmed"; // seat held and paid
    public const string Declined = "declined";   // seat released
    public const string SoldOut = "sold_out";    // never held a seat
    public const string Expired = "expired";     // gave up; seat released, any late charge is refunded
}

public sealed record Booking(Guid Id, Guid EventId, string CustomerId, int AmountCents, string Status);

public sealed record EventView(string EventId, string Name, int Capacity, int PriceCents, long SeatsBooked);

/// <summary>
/// All state lives in PostgreSQL. Every state change is conditional on the current state,
/// so concurrent requests and instances converge on one outcome. All clocks are the database's.
/// </summary>
public sealed class BookingStore(NpgsqlDataSource db)
{
    public async Task InitializeAsync()
    {
        await using var connection = await db.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();

        // The advisory lock stops instances that start together from racing on CREATE.
        await using var command = new NpgsqlCommand(
            """
            SELECT pg_advisory_xact_lock(727274001);

            CREATE TABLE IF NOT EXISTS events (
                id          uuid PRIMARY KEY,
                name        text NOT NULL,
                capacity    integer NOT NULL CHECK (capacity >= 0),
                price_cents integer NOT NULL CHECK (price_cents >= 0),
                seats_taken integer NOT NULL DEFAULT 0,
                CHECK (seats_taken >= 0 AND seats_taken <= capacity)
            );

            CREATE TABLE IF NOT EXISTS bookings (
                id              uuid PRIMARY KEY,
                event_id        uuid NOT NULL REFERENCES events (id),
                customer_id     text NOT NULL,
                idempotency_key text NOT NULL,
                amount_cents    integer NOT NULL,
                status          text NOT NULL
                    CHECK (status IN ('pending', 'confirmed', 'declined', 'sold_out', 'expired')),
                charge_id       text,
                created_at      timestamptz NOT NULL DEFAULT now(),
                last_attempt_at timestamptz NOT NULL DEFAULT now(),
                next_check_at   timestamptz,
                UNIQUE (event_id, customer_id, idempotency_key)
            );

            CREATE INDEX IF NOT EXISTS bookings_due ON bookings (next_check_at)
                WHERE next_check_at IS NOT NULL;
            CREATE INDEX IF NOT EXISTS bookings_confirmed ON bookings (event_id)
                WHERE status = 'confirmed';
            """, connection, transaction);
        await command.ExecuteNonQueryAsync();
        await transaction.CommitAsync();
    }

    public async Task<Guid> CreateEventAsync(string name, int capacity, int priceCents)
    {
        var id = Guid.NewGuid();
        await using var command = db.CreateCommand(
            "INSERT INTO events (id, name, capacity, price_cents) VALUES (@id, @name, @capacity, @price)");
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("name", name);
        command.Parameters.AddWithValue("capacity", capacity);
        command.Parameters.AddWithValue("price", priceCents);
        await command.ExecuteNonQueryAsync();
        return id;
    }

    public async Task<EventView?> GetEventAsync(Guid id)
    {
        await using var command = db.CreateCommand(
            """
            SELECT name, capacity, price_cents,
                   (SELECT count(*) FROM bookings WHERE event_id = events.id AND status = 'confirmed')
            FROM events WHERE id = @id
            """);
        command.Parameters.AddWithValue("id", id);
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync()
            ? new EventView(id.ToString(), reader.GetString(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetInt64(3))
            : null;
    }

    /// <summary>
    /// Returns the booking for this request, creating it (and holding a seat) if it is new.
    /// Returns null when the event does not exist.
    /// </summary>
    public async Task<Booking?> ReserveAsync(Guid eventId, string customerId, string key)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await TryReserveAsync(eventId, customerId, key);
            }
            catch (PostgresException e) when (attempt < 3 && e.SqlState is
                PostgresErrorCodes.SerializationFailure or PostgresErrorCodes.DeadlockDetected)
            {
                // The transaction was rolled back as a whole, so it is safe to run again.
            }
        }
    }

    private async Task<Booking?> TryReserveAsync(Guid eventId, string customerId, string key)
    {
        await using var connection = await db.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted);

        NpgsqlCommand Command(string sql) => new(sql, connection, transaction);

        int price;
        await using (var find = Command("SELECT price_cents FROM events WHERE id = @event"))
        {
            find.Parameters.AddWithValue("event", eventId);
            if (await find.ExecuteScalarAsync() is not int found) return null;
            price = found;
        }

        var id = Guid.NewGuid();
        int inserted;
        // A concurrent duplicate blocks here until the first one commits, then inserts nothing.
        await using (var insert = Command(
            """
            INSERT INTO bookings (id, event_id, customer_id, idempotency_key, amount_cents, status, next_check_at)
            VALUES (@id, @event, @customer, @key, @amount, 'pending', now() + interval '30 seconds')
            ON CONFLICT (event_id, customer_id, idempotency_key) DO NOTHING
            """))
        {
            insert.Parameters.AddWithValue("id", id);
            insert.Parameters.AddWithValue("event", eventId);
            insert.Parameters.AddWithValue("customer", customerId);
            insert.Parameters.AddWithValue("key", key);
            insert.Parameters.AddWithValue("amount", price);
            inserted = await insert.ExecuteNonQueryAsync();
        }

        if (inserted == 1)
        {
            // The capacity limit: one atomic statement, backed by the CHECK constraint.
            await using var take = Command(
                "UPDATE events SET seats_taken = seats_taken + 1 WHERE id = @event AND seats_taken < capacity");
            take.Parameters.AddWithValue("event", eventId);
            var status = await take.ExecuteNonQueryAsync() == 0 ? BookingStatus.SoldOut
                : price == 0 ? BookingStatus.Confirmed // nothing to charge
                : BookingStatus.Pending;

            if (status != BookingStatus.Pending)
            {
                await using var finish = Command(
                    "UPDATE bookings SET status = @status, next_check_at = NULL WHERE id = @id");
                finish.Parameters.AddWithValue("status", status);
                finish.Parameters.AddWithValue("id", id);
                await finish.ExecuteNonQueryAsync();
            }

            await transaction.CommitAsync();
            return new Booking(id, eventId, customerId, price, status);
        }

        // A repeat of an earlier request. Mark it as active so it is not expired while we retry the charge.
        await using (var touch = Command(
            """
            UPDATE bookings SET last_attempt_at = now()
            WHERE event_id = @event AND customer_id = @customer AND idempotency_key = @key AND status = 'pending'
            """))
        {
            touch.Parameters.AddWithValue("event", eventId);
            touch.Parameters.AddWithValue("customer", customerId);
            touch.Parameters.AddWithValue("key", key);
            await touch.ExecuteNonQueryAsync();
        }

        Booking existing;
        await using (var select = Command(
            """
            SELECT id, amount_cents, status FROM bookings
            WHERE event_id = @event AND customer_id = @customer AND idempotency_key = @key
            """))
        {
            select.Parameters.AddWithValue("event", eventId);
            select.Parameters.AddWithValue("customer", customerId);
            select.Parameters.AddWithValue("key", key);
            await using var reader = await select.ExecuteReaderAsync();
            await reader.ReadAsync();
            existing = new Booking(reader.GetGuid(0), eventId, customerId, reader.GetInt32(1), reader.GetString(2));
        }

        await transaction.CommitAsync();
        return existing;
    }

    public async Task<string> GetStatusAsync(Guid id)
    {
        await using var command = db.CreateCommand("SELECT status FROM bookings WHERE id = @id");
        command.Parameters.AddWithValue("id", id);
        return (string)(await command.ExecuteScalarAsync())!;
    }

    public async Task ConfirmAsync(Guid id, string chargeId)
    {
        // If the booking was already given up, the money has to go back: make it due for the reconciler now.
        await using var command = db.CreateCommand(
            """
            UPDATE bookings SET
                status        = CASE WHEN status = 'pending' THEN 'confirmed' ELSE status END,
                next_check_at = CASE WHEN status = 'pending' THEN NULL ELSE now() END,
                charge_id     = @charge
            WHERE id = @id AND status IN ('pending', 'declined', 'expired')
            """);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("charge", chargeId);
        await command.ExecuteNonQueryAsync();
    }

    public async Task DeclineAsync(Guid id)
    {
        await using var command = db.CreateCommand(
            """
            WITH released AS (
                UPDATE bookings SET status = 'declined', next_check_at = NULL
                WHERE id = @id AND status = 'pending'
                RETURNING event_id
            )
            UPDATE events SET seats_taken = seats_taken - 1
            FROM released WHERE events.id = released.event_id
            """);
        command.Parameters.AddWithValue("id", id);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>Gives up on a pending booking that no request has touched for <paramref name="idleFor"/>.</summary>
    public async Task ExpireAsync(Guid id, TimeSpan idleFor)
    {
        await using var command = db.CreateCommand(
            """
            WITH released AS (
                UPDATE bookings SET status = 'expired', next_check_at = now() + interval '1 minute'
                WHERE id = @id AND status = 'pending' AND last_attempt_at <= now() - @idle
                RETURNING event_id
            )
            UPDATE events SET seats_taken = seats_taken - 1
            FROM released WHERE events.id = released.event_id
            """);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("idle", idleFor);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>
    /// Takes one booking that needs checking. Pushing next_check_at ahead keeps other instances
    /// off it, and is also the retry delay if the check fails.
    /// </summary>
    public async Task<(Guid Id, string Status)?> ClaimDueAsync()
    {
        await using var command = db.CreateCommand(
            """
            UPDATE bookings SET next_check_at = now() + interval '1 minute'
            WHERE id = (
                SELECT id FROM bookings WHERE next_check_at <= now()
                ORDER BY next_check_at LIMIT 1
                FOR UPDATE SKIP LOCKED
            )
            RETURNING id, status
            """);
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync() ? (reader.GetGuid(0), reader.GetString(1)) : null;
    }

    /// <summary>Keeps looking for late charges for a day, less often as the booking gets older.</summary>
    public async Task ScheduleWatchAsync(Guid id)
    {
        await using var command = db.CreateCommand(
            """
            UPDATE bookings SET next_check_at =
                CASE WHEN now() < created_at + interval '24 hours'
                     THEN now() + greatest(interval '1 minute', (now() - created_at) / 4)
                END
            WHERE id = @id AND status IN ('declined', 'expired')
            """);
        command.Parameters.AddWithValue("id", id);
        await command.ExecuteNonQueryAsync();
    }
}
