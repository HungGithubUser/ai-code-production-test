using Npgsql;

namespace BookingService;

public static class BookingStatus
{
    public const string Pending = "pending";     // seat held, payment outcome not yet known
    public const string Confirmed = "confirmed"; // paid
    public const string Declined = "declined";   // payment declined, seat released
    public const string SoldOut = "sold_out";    // stored so a repeated key gets the same answer
}

public sealed record Event(Guid Id, string Name, int Capacity, long PriceCents, long SeatsBooked);

public sealed record Booking(Guid Id, Guid EventId, string CustomerId, long AmountCents, string Status);

/// <summary>Booking is null when the event is unknown or when every free seat is held by a pending payment.</summary>
public sealed record Reservation(Booking? Booking, bool SeatsHeld = false);

public sealed class BookingStore(NpgsqlDataSource db)
{
    private const string BookingColumns = "id, event_id, customer_id, amount_cents, status";

    public async Task InitializeAsync()
    {
        await using var connection = await db.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();

        // Both instances may start at the same time; the lock serializes schema creation.
        await using var command = new NpgsqlCommand("""
            SELECT pg_advisory_xact_lock(727274001);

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
                idempotency_key text NOT NULL UNIQUE,
                amount_cents    bigint NOT NULL,
                status          text NOT NULL CHECK (status IN ('pending', 'confirmed', 'declined', 'sold_out')),
                charge_id       text,
                attempts        integer NOT NULL DEFAULT 0,
                lock_token      uuid,
                locked_until    timestamptz,
                last_attempt_at timestamptz,
                audit_after     timestamptz,
                created_at      timestamptz NOT NULL DEFAULT now()
            );

            CREATE INDEX IF NOT EXISTS bookings_event_status ON bookings (event_id, status);
            CREATE INDEX IF NOT EXISTS bookings_pending ON bookings (created_at) WHERE status = 'pending';
            CREATE INDEX IF NOT EXISTS bookings_audit ON bookings (audit_after) WHERE audit_after IS NOT NULL;
            """, connection, transaction);
        await command.ExecuteNonQueryAsync();
        await transaction.CommitAsync();
    }

    public async Task<Guid> CreateEventAsync(string name, int capacity, long priceCents)
    {
        var id = Guid.NewGuid();
        await using var command = db.CreateCommand(
            "INSERT INTO events (id, name, capacity, price_cents) VALUES ($1, $2, $3, $4)");
        AddParameters(command, id, name, capacity, priceCents);
        await command.ExecuteNonQueryAsync();
        return id;
    }

    public async Task<Event?> GetEventAsync(Guid id)
    {
        await using var command = db.CreateCommand("""
            SELECT e.id, e.name, e.capacity, e.price_cents,
                   (SELECT count(*) FROM bookings b WHERE b.event_id = e.id AND b.status = 'confirmed')
            FROM events e WHERE e.id = $1
            """);
        AddParameters(command, id);
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync()
            ? new Event(reader.GetGuid(0), reader.GetString(1), reader.GetInt32(2), reader.GetInt64(3), reader.GetInt64(4))
            : null;
    }

    public async Task<Booking?> FindByKeyAsync(string key)
    {
        await using var command = db.CreateCommand($"SELECT {BookingColumns} FROM bookings WHERE idempotency_key = $1");
        AddParameters(command, key);
        return await ReadBookingAsync(command);
    }

    public async Task<Booking> GetAsync(Guid id)
    {
        await using var command = db.CreateCommand($"SELECT {BookingColumns} FROM bookings WHERE id = $1");
        AddParameters(command, id);
        return await ReadBookingAsync(command) ?? throw new InvalidOperationException($"Booking {id} not found.");
    }

    /// <summary>Holds a seat (or records sold out) for a key, serialized per event by a row lock.</summary>
    public async Task<Reservation> ReserveAsync(Guid eventId, string key, string customerId)
    {
        await using (var connection = await db.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            int capacity;
            long priceCents;
            await using (var lockEvent = new NpgsqlCommand(
                "SELECT capacity, price_cents FROM events WHERE id = $1 FOR UPDATE", connection, transaction))
            {
                AddParameters(lockEvent, eventId);
                await using var reader = await lockEvent.ExecuteReaderAsync();
                if (!await reader.ReadAsync()) return new Reservation(null);
                capacity = reader.GetInt32(0);
                priceCents = reader.GetInt64(1);
            }

            await using (var find = new NpgsqlCommand(
                $"SELECT {BookingColumns} FROM bookings WHERE idempotency_key = $1", connection, transaction))
            {
                AddParameters(find, key);
                if (await ReadBookingAsync(find) is { } existing) return new Reservation(existing);
            }

            long confirmed, pending;
            await using (var count = new NpgsqlCommand("""
                SELECT count(*) FILTER (WHERE status = 'confirmed'), count(*) FILTER (WHERE status = 'pending')
                FROM bookings WHERE event_id = $1 AND status IN ('confirmed', 'pending')
                """, connection, transaction))
            {
                AddParameters(count, eventId);
                await using var reader = await count.ExecuteReaderAsync();
                await reader.ReadAsync();
                confirmed = reader.GetInt64(0);
                pending = reader.GetInt64(1);
            }

            var soldOut = confirmed >= capacity;
            if (!soldOut && confirmed + pending >= capacity) return new Reservation(null, SeatsHeld: true);

            var booking = new Booking(Guid.NewGuid(), eventId, customerId, priceCents,
                soldOut ? BookingStatus.SoldOut : BookingStatus.Pending);

            await using var insert = new NpgsqlCommand("""
                INSERT INTO bookings (id, event_id, customer_id, idempotency_key, amount_cents, status)
                VALUES ($1, $2, $3, $4, $5, $6)
                ON CONFLICT (idempotency_key) DO NOTHING
                """, connection, transaction);
            AddParameters(insert, booking.Id, eventId, customerId, key, priceCents, booking.Status);
            if (await insert.ExecuteNonQueryAsync() == 1)
            {
                await transaction.CommitAsync();
                return new Reservation(booking);
            }
        }

        // The same key was inserted concurrently (for another event, so the row lock did not serialize us).
        return new Reservation(await FindByKeyAsync(key));
    }

    /// <summary>Takes the exclusive, expiring right to call the payment provider for a pending booking.</summary>
    public async Task<bool> TryClaimAsync(Guid id, Guid token, TimeSpan lease)
    {
        await using var command = db.CreateCommand("""
            UPDATE bookings
            SET lock_token = $2, locked_until = now() + $3, last_attempt_at = now(), attempts = attempts + 1
            WHERE id = $1 AND status = 'pending' AND (locked_until IS NULL OR locked_until < now())
            """);
        AddParameters(command, id, token, lease);
        return await command.ExecuteNonQueryAsync() == 1;
    }

    public async Task ReleaseAsync(Guid id, Guid token)
    {
        await using var command = db.CreateCommand(
            "UPDATE bookings SET locked_until = NULL, lock_token = NULL WHERE id = $1 AND lock_token = $2");
        AddParameters(command, id, token);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>A successful charge is definitive, so this does not require the lease.</summary>
    public async Task ConfirmAsync(Guid id, string chargeId)
    {
        await using var command = db.CreateCommand("""
            UPDATE bookings SET status = 'confirmed', charge_id = $2, locked_until = NULL, lock_token = NULL
            WHERE id = $1 AND status = 'pending'
            """);
        AddParameters(command, id, chargeId);
        await command.ExecuteNonQueryAsync();

        // If the booking was declined in the meantime, the charge must be refunded.
        await using var audit = db.CreateCommand(
            "UPDATE bookings SET audit_after = now() WHERE id = $1 AND status = 'declined'");
        AddParameters(audit, id);
        await audit.ExecuteNonQueryAsync();
    }

    public async Task DeclineAsync(Guid id, Guid token)
    {
        // After more than one attempt an earlier request may still be in flight at the provider,
        // so check later that no money was taken after all.
        await using var command = db.CreateCommand("""
            UPDATE bookings
            SET status = 'declined', locked_until = NULL, lock_token = NULL,
                audit_after = CASE WHEN attempts > 1 THEN now() + interval '5 minutes' END
            WHERE id = $1 AND status = 'pending' AND lock_token = $2
            """);
        AddParameters(command, id, token);
        await command.ExecuteNonQueryAsync();
    }

    public async Task<List<Booking>> GetStalePendingAsync()
    {
        await using var command = db.CreateCommand($"""
            SELECT {BookingColumns} FROM bookings
            WHERE status = 'pending'
              AND (locked_until IS NULL OR locked_until < now())
              AND coalesce(last_attempt_at, created_at) < now() - interval '15 seconds'
            ORDER BY coalesce(last_attempt_at, created_at)
            LIMIT 20
            """);
        await using var reader = await command.ExecuteReaderAsync();
        var bookings = new List<Booking>();
        while (await reader.ReadAsync()) bookings.Add(Map(reader));
        return bookings;
    }

    /// <summary>Returns declined bookings due for a check, postponing them so the other instance skips them.</summary>
    public async Task<List<Guid>> ClaimAuditsAsync()
    {
        await using var command = db.CreateCommand("""
            UPDATE bookings SET audit_after = now() + interval '1 minute'
            WHERE id IN (SELECT id FROM bookings WHERE audit_after < now() LIMIT 20 FOR UPDATE SKIP LOCKED)
            RETURNING id
            """);
        await using var reader = await command.ExecuteReaderAsync();
        var ids = new List<Guid>();
        while (await reader.ReadAsync()) ids.Add(reader.GetGuid(0));
        return ids;
    }

    public async Task CompleteAuditAsync(Guid id)
    {
        await using var command = db.CreateCommand("UPDATE bookings SET audit_after = NULL WHERE id = $1");
        AddParameters(command, id);
        await command.ExecuteNonQueryAsync();
    }

    private static void AddParameters(NpgsqlCommand command, params object[] values)
    {
        foreach (var value in values) command.Parameters.Add(new NpgsqlParameter { Value = value });
    }

    private static async Task<Booking?> ReadBookingAsync(NpgsqlCommand command)
    {
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync() ? Map(reader) : null;
    }

    private static Booking Map(NpgsqlDataReader reader) =>
        new(reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetInt64(3), reader.GetString(4));
}
