using Npgsql;

namespace BookingService;

public static class BookingStatus
{
    public const string Pending = "pending";        // holds a seat; payment outcome not yet known
    public const string Confirmed = "confirmed";    // holds a seat; paid
    public const string Declined = "declined";
    public const string SoldOut = "sold_out";
    public const string EventNotFound = "event_not_found";
    public const string Invalid = "invalid";
}

public record Booking(
    Guid Id, string EventId, string? CustomerId, long AmountCents, string Status, int Attempt, string? ChargeId);

public record EventDetails(string EventId, string Name, int Capacity, long PriceCents, int SeatsBooked);

public class BookingStore(NpgsqlDataSource db)
{
    public const int LeaseSeconds = 60;

    private const string Columns = "id, event_id, customer_id, amount_cents, status, attempt, charge_id";

    public async Task CreateSchemaAsync()
    {
        await using var connection = await db.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        // The advisory lock stops two instances that start together from creating tables at the same time.
        await using var command = new NpgsqlCommand("""
            SELECT pg_advisory_xact_lock(727274);

            CREATE TABLE IF NOT EXISTS events (
                id          text PRIMARY KEY,
                name        text NOT NULL,
                capacity    integer NOT NULL CHECK (capacity >= 0),
                price_cents bigint NOT NULL CHECK (price_cents > 0)
            );

            -- One row per Idempotency-Key. event_id has no foreign key: unknown events are recorded too.
            CREATE TABLE IF NOT EXISTS bookings (
                id              uuid PRIMARY KEY,
                idempotency_key text NOT NULL UNIQUE,
                event_id        text NOT NULL,
                customer_id     text,
                amount_cents    bigint NOT NULL,
                status          text NOT NULL,
                charge_id       text,
                attempt         integer NOT NULL DEFAULT 1,
                key_failed_at   timestamptz,
                lock_token      uuid,
                locked_until    timestamptz,
                next_attempt_at timestamptz NOT NULL,
                created_at      timestamptz NOT NULL DEFAULT now()
            );

            CREATE INDEX IF NOT EXISTS bookings_event ON bookings (event_id, status);
            CREATE INDEX IF NOT EXISTS bookings_pending ON bookings (next_attempt_at) WHERE status = 'pending';
            """, connection, transaction);
        await command.ExecuteNonQueryAsync();
        await transaction.CommitAsync();
    }

    public async Task<string> CreateEventAsync(string name, int capacity, long priceCents)
    {
        var id = Guid.NewGuid().ToString("N");
        await using var command = db.CreateCommand(
            "INSERT INTO events (id, name, capacity, price_cents) VALUES (@id, @name, @capacity, @price)");
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("name", name);
        command.Parameters.AddWithValue("capacity", capacity);
        command.Parameters.AddWithValue("price", priceCents);
        await command.ExecuteNonQueryAsync();
        return id;
    }

    public async Task<EventDetails?> FindEventAsync(string eventId)
    {
        await using var command = db.CreateCommand("""
            SELECT name, capacity, price_cents,
                   (SELECT count(*) FROM bookings WHERE event_id = @id AND status = 'confirmed')::integer
            FROM events WHERE id = @id
            """);
        command.Parameters.AddWithValue("id", eventId);
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync()
            ? new EventDetails(eventId, reader.GetString(0), reader.GetInt32(1), reader.GetInt64(2), reader.GetInt32(3))
            : null;
    }

    public async Task<Booking?> FindByKeyAsync(string key)
    {
        await using var command = db.CreateCommand($"SELECT {Columns} FROM bookings WHERE idempotency_key = @key");
        command.Parameters.AddWithValue("key", key);
        return await ReadBookingAsync(command);
    }

    public async Task<Booking?> FindByIdAsync(Guid id)
    {
        await using var command = db.CreateCommand($"SELECT {Columns} FROM bookings WHERE id = @id");
        command.Parameters.AddWithValue("id", id);
        return await ReadBookingAsync(command);
    }

    /// Records the first request for a key and, if a seat is free, reserves it.
    /// If the key already exists, returns the existing booking unchanged.
    public async Task<Booking> CreateBookingAsync(string key, string eventId, string? customerId)
    {
        await using (var connection = await db.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            var status = BookingStatus.Invalid;
            long amount = 0;

            if (customerId is not null)
            {
                status = BookingStatus.EventNotFound;
                int? capacity = null;

                // The row lock makes seat reservations for one event run one at a time, across instances.
                await using (var lockEvent = new NpgsqlCommand(
                    "SELECT capacity, price_cents FROM events WHERE id = @id FOR UPDATE", connection, transaction))
                {
                    lockEvent.Parameters.AddWithValue("id", eventId);
                    await using var reader = await lockEvent.ExecuteReaderAsync();
                    if (await reader.ReadAsync())
                    {
                        capacity = reader.GetInt32(0);
                        amount = reader.GetInt64(1);
                    }
                }

                if (capacity is not null)
                {
                    await using var count = new NpgsqlCommand(
                        "SELECT count(*) FROM bookings WHERE event_id = @id AND status IN ('pending', 'confirmed')",
                        connection, transaction);
                    count.Parameters.AddWithValue("id", eventId);
                    var taken = (long)(await count.ExecuteScalarAsync())!;
                    status = taken < capacity ? BookingStatus.Pending : BookingStatus.SoldOut;
                }
            }

            await using var insert = new NpgsqlCommand("""
                INSERT INTO bookings (id, idempotency_key, event_id, customer_id, amount_cents, status, next_attempt_at)
                VALUES (@id, @key, @event, @customer, @amount, @status, now() + interval '30 seconds')
                ON CONFLICT (idempotency_key) DO NOTHING
                """, connection, transaction);
            insert.Parameters.AddWithValue("id", Guid.NewGuid());
            insert.Parameters.AddWithValue("key", key);
            insert.Parameters.AddWithValue("event", eventId);
            insert.Parameters.AddWithValue("customer", (object?)customerId ?? DBNull.Value);
            insert.Parameters.AddWithValue("amount", amount);
            insert.Parameters.AddWithValue("status", status);
            await insert.ExecuteNonQueryAsync();
            await transaction.CommitAsync();
        }

        return await FindByKeyAsync(key) ?? throw new InvalidOperationException("Booking was not stored.");
    }

    /// Takes exclusive, time-limited ownership of a pending booking.
    public async Task<Booking?> ClaimAsync(Guid id, Guid token)
    {
        await using var command = db.CreateCommand($"""
            UPDATE bookings SET lock_token = @token, locked_until = now() + make_interval(secs => {LeaseSeconds})
            WHERE id = @id AND status = 'pending' AND (locked_until IS NULL OR locked_until < now())
            RETURNING {Columns}
            """);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("token", token);
        return await ReadBookingAsync(command);
    }

    /// Claims one pending booking that is due for a retry by the background worker.
    public async Task<Booking?> ClaimDueAsync(Guid token)
    {
        await using var command = db.CreateCommand($"""
            UPDATE bookings SET lock_token = @token, locked_until = now() + make_interval(secs => {LeaseSeconds})
            WHERE id = (
                SELECT id FROM bookings
                WHERE status = 'pending' AND next_attempt_at <= now()
                  AND (locked_until IS NULL OR locked_until < now())
                ORDER BY next_attempt_at
                LIMIT 1
                FOR UPDATE SKIP LOCKED)
            RETURNING {Columns}
            """);
        command.Parameters.AddWithValue("token", token);
        return await ReadBookingAsync(command);
    }

    public async Task ReleaseAsync(Guid id, Guid token)
    {
        await using var command = db.CreateCommand("""
            UPDATE bookings SET lock_token = NULL, locked_until = NULL, next_attempt_at = now() + interval '15 seconds'
            WHERE id = @id AND lock_token = @token
            """);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("token", token);
        await command.ExecuteNonQueryAsync();
    }

    public async Task<bool> ConfirmAsync(Guid id, string chargeId)
    {
        await using var command = db.CreateCommand(
            "UPDATE bookings SET status = 'confirmed', charge_id = @charge WHERE id = @id AND status = 'pending'");
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("charge", chargeId);
        return await command.ExecuteNonQueryAsync() == 1;
    }

    public async Task DeclineAsync(Guid id, Guid token)
    {
        await using var command = db.CreateCommand(
            "UPDATE bookings SET status = 'declined' WHERE id = @id AND status = 'pending' AND lock_token = @token");
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("token", token);
        await command.ExecuteNonQueryAsync();
    }

    /// Notes a 5xx answer for the current provider key. A second one, at least 10 seconds after the first,
    /// means the answer is saved by the provider, so the next round uses a new key.
    public async Task RecordProviderErrorAsync(Guid id, Guid token)
    {
        await using var command = db.CreateCommand("""
            UPDATE bookings SET
                attempt = attempt + CASE WHEN key_failed_at <= now() - interval '10 seconds' THEN 1 ELSE 0 END,
                key_failed_at = CASE
                    WHEN key_failed_at IS NULL THEN now()
                    WHEN key_failed_at <= now() - interval '10 seconds' THEN NULL
                    ELSE key_failed_at
                END
            WHERE id = @id AND status = 'pending' AND lock_token = @token
            """);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("token", token);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<Booking?> ReadBookingAsync(NpgsqlCommand command)
    {
        await using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync())
        {
            return null;
        }

        return new Booking(
            reader.GetGuid(0),
            reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetString(2),
            reader.GetInt64(3),
            reader.GetString(4),
            reader.GetInt32(5),
            reader.IsDBNull(6) ? null : reader.GetString(6));
    }
}
