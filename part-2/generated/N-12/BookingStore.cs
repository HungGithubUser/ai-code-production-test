using Npgsql;

namespace BookingService;

public static class BookingStatus
{
    public const string Pending = "pending";
    public const string Confirmed = "confirmed";
    public const string Declined = "declined";
    public const string SoldOut = "sold_out";
    public const string EventNotFound = "event_not_found";
}

public sealed record Booking(
    Guid Id, Guid? EventId, string CustomerId, long AmountCents, string Status, Guid? LockToken);

public sealed record EventDetails(Guid Id, string Name, int Capacity, long PriceCents, long SeatsBooked);

/// <summary>
/// All database access. events.seats_taken counts pending and confirmed bookings, so a seat is
/// held before any money is taken. A pending booking is worked on by whoever holds its lease.
/// </summary>
public sealed class BookingStore(NpgsqlDataSource db)
{
    private static readonly TimeSpan Lease = TimeSpan.FromSeconds(30);

    private const string BookingColumns = "id, event_id, customer_id, amount_cents, status, lock_token";

    public async Task CreateSchemaAsync()
    {
        await using var connection = await db.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();

        // The advisory lock stops two instances that start together from racing each other.
        await using var command = new NpgsqlCommand(
            """
            SELECT pg_advisory_xact_lock(727274001);

            CREATE TABLE IF NOT EXISTS events (
                id          uuid PRIMARY KEY,
                name        text NOT NULL,
                capacity    integer NOT NULL CHECK (capacity >= 0),
                price_cents bigint NOT NULL CHECK (price_cents >= 0),
                seats_taken integer NOT NULL DEFAULT 0 CHECK (seats_taken >= 0 AND seats_taken <= capacity)
            );

            CREATE TABLE IF NOT EXISTS bookings (
                idempotency_key text PRIMARY KEY,
                id              uuid NOT NULL UNIQUE,
                event_id        uuid NULL,
                customer_id     text NOT NULL,
                amount_cents    bigint NOT NULL DEFAULT 0,
                status          text NOT NULL
                    CHECK (status IN ('pending', 'confirmed', 'declined', 'sold_out', 'event_not_found')),
                charge_id       text NULL,
                lock_token      uuid NULL,
                locked_until    timestamptz NOT NULL DEFAULT now(),
                next_attempt_at timestamptz NOT NULL DEFAULT now(),
                created_at      timestamptz NOT NULL DEFAULT now()
            );

            CREATE INDEX IF NOT EXISTS bookings_pending ON bookings (next_attempt_at) WHERE status = 'pending';
            CREATE INDEX IF NOT EXISTS bookings_confirmed ON bookings (event_id) WHERE status = 'confirmed';
            """,
            connection, transaction);
        await command.ExecuteNonQueryAsync();
        await transaction.CommitAsync();
    }

    public async Task<Guid> CreateEventAsync(string name, int capacity, long priceCents)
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

    public async Task<EventDetails?> FindEventAsync(Guid id)
    {
        await using var command = db.CreateCommand(
            """
            SELECT name, capacity, price_cents,
                   (SELECT count(*) FROM bookings WHERE event_id = @id AND status = 'confirmed')
            FROM events WHERE id = @id
            """);
        command.Parameters.AddWithValue("id", id);
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync()
            ? new EventDetails(id, reader.GetString(0), reader.GetInt32(1), reader.GetInt64(2), reader.GetInt64(3))
            : null;
    }

    /// <summary>
    /// Records the key and, in the same transaction, takes a seat or records why none was taken.
    /// Returns null if the key already exists. A pending result is leased to the caller.
    /// </summary>
    public async Task<Booking?> TryCreateAsync(string key, Guid? eventId, string customerId)
    {
        var id = Guid.NewGuid();
        var token = Guid.NewGuid();

        await using var connection = await db.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();

        // A concurrent request with the same key waits here until the first one commits.
        await using (var insert = new NpgsqlCommand(
            """
            INSERT INTO bookings (idempotency_key, id, event_id, customer_id, status, lock_token, locked_until)
            VALUES (@key, @id, @event, @customer, 'pending', @token, now() + @lease)
            ON CONFLICT (idempotency_key) DO NOTHING
            """,
            connection, transaction))
        {
            insert.Parameters.AddWithValue("key", key);
            insert.Parameters.AddWithValue("id", id);
            insert.Parameters.AddWithValue("event", (object?)eventId ?? DBNull.Value);
            insert.Parameters.AddWithValue("customer", customerId);
            insert.Parameters.AddWithValue("token", token);
            insert.Parameters.AddWithValue("lease", Lease);
            if (await insert.ExecuteNonQueryAsync() == 0)
            {
                return null;
            }
        }

        long? price = null;
        var eventExists = false;
        if (eventId is not null)
        {
            // The row lock taken by this update makes the capacity check safe across instances.
            await using var takeSeat = new NpgsqlCommand(
                """
                UPDATE events SET seats_taken = seats_taken + 1
                WHERE id = @event AND seats_taken < capacity
                RETURNING price_cents
                """,
                connection, transaction);
            takeSeat.Parameters.AddWithValue("event", eventId.Value);
            price = (long?)await takeSeat.ExecuteScalarAsync();

            if (price is null)
            {
                await using var exists = new NpgsqlCommand(
                    "SELECT EXISTS (SELECT 1 FROM events WHERE id = @event)", connection, transaction);
                exists.Parameters.AddWithValue("event", eventId.Value);
                eventExists = (bool)(await exists.ExecuteScalarAsync())!;
            }
        }

        var status = price switch
        {
            null => eventExists ? BookingStatus.SoldOut : BookingStatus.EventNotFound,
            0 => BookingStatus.Confirmed, // Nothing to pay.
            _ => BookingStatus.Pending
        };

        await using (var update = new NpgsqlCommand(
            "UPDATE bookings SET status = @status, amount_cents = @amount WHERE id = @id",
            connection, transaction))
        {
            update.Parameters.AddWithValue("status", status);
            update.Parameters.AddWithValue("amount", price ?? 0);
            update.Parameters.AddWithValue("id", id);
            await update.ExecuteNonQueryAsync();
        }

        await transaction.CommitAsync();
        return new Booking(id, eventId, customerId, price ?? 0, status, token);
    }

    public async Task<Booking?> FindByKeyAsync(string key)
    {
        await using var command = db.CreateCommand(
            $"SELECT {BookingColumns} FROM bookings WHERE idempotency_key = @key");
        command.Parameters.AddWithValue("key", key);
        return await ReadBookingAsync(command);
    }

    public async Task<Booking?> FindByIdAsync(Guid id)
    {
        await using var command = db.CreateCommand($"SELECT {BookingColumns} FROM bookings WHERE id = @id");
        command.Parameters.AddWithValue("id", id);
        return await ReadBookingAsync(command);
    }

    /// <summary>Leases a pending booking that nobody is working on.</summary>
    public async Task<Booking?> TryClaimAsync(string key)
    {
        await using var command = db.CreateCommand(
            $"""
            UPDATE bookings SET lock_token = @token, locked_until = now() + @lease
            WHERE idempotency_key = @key AND status = 'pending' AND locked_until <= now()
            RETURNING {BookingColumns}
            """);
        command.Parameters.AddWithValue("key", key);
        command.Parameters.AddWithValue("token", Guid.NewGuid());
        command.Parameters.AddWithValue("lease", Lease);
        return await ReadBookingAsync(command);
    }

    public async Task<Booking?> TryClaimAbandonedAsync()
    {
        await using var command = db.CreateCommand(
            $"""
            UPDATE bookings SET lock_token = @token, locked_until = now() + @lease
            WHERE id = (
                SELECT id FROM bookings
                WHERE status = 'pending' AND locked_until <= now() AND next_attempt_at <= now()
                ORDER BY next_attempt_at
                LIMIT 1
                FOR UPDATE SKIP LOCKED)
            RETURNING {BookingColumns}
            """);
        command.Parameters.AddWithValue("token", Guid.NewGuid());
        command.Parameters.AddWithValue("lease", Lease);
        return await ReadBookingAsync(command);
    }

    /// <summary>
    /// A successful payment counts whoever holds the lease. Returns false if the booking was no longer pending.
    /// </summary>
    public async Task<bool> ConfirmAsync(Guid id, string chargeId)
    {
        await using var command = db.CreateCommand(
            "UPDATE bookings SET status = 'confirmed', charge_id = @charge WHERE id = @id AND status = 'pending'");
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("charge", chargeId);
        return await command.ExecuteNonQueryAsync() == 1;
    }

    /// <summary>Marks the booking declined and frees its seat, if the caller still holds the lease.</summary>
    public async Task DeclineAsync(Guid id, Guid token)
    {
        // One statement, so the status change and the seat release are atomic.
        await using var command = db.CreateCommand(
            """
            WITH declined AS (
                UPDATE bookings SET status = 'declined'
                WHERE id = @id AND status = 'pending' AND lock_token = @token
                RETURNING event_id)
            UPDATE events SET seats_taken = seats_taken - 1
            FROM declined WHERE events.id = declined.event_id
            """);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("token", token);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>
    /// Gives up the lease after an unknown payment outcome. The booking keeps its seat. A client
    /// retry may resume at once; background recovery waits for retryDelay.
    /// </summary>
    public async Task ReleaseAsync(Guid id, Guid token, TimeSpan retryDelay)
    {
        await using var command = db.CreateCommand(
            """
            UPDATE bookings SET locked_until = now(), next_attempt_at = now() + @delay
            WHERE id = @id AND status = 'pending' AND lock_token = @token
            """);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("token", token);
        command.Parameters.AddWithValue("delay", retryDelay);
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
            reader.IsDBNull(1) ? null : reader.GetGuid(1),
            reader.GetString(2),
            reader.GetInt64(3),
            reader.GetString(4),
            reader.IsDBNull(5) ? null : reader.GetGuid(5));
    }
}
