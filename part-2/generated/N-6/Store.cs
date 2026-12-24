using Npgsql;
using NpgsqlTypes;

namespace BookingService;

public static class BookingStatus
{
    /// <summary>Holds a seat; the payment outcome is not yet known.</summary>
    public const string Pending = "pending";
    public const string Confirmed = "confirmed";
    public const string Declined = "declined";
    public const string SoldOut = "sold_out";
}

public sealed record Booking(Guid Id, Guid EventId, string CustomerId, long AmountCents, string Status);

public sealed record EventView(string EventId, string Name, int Capacity, long PriceCents, long SeatsBooked);

public sealed class Store(NpgsqlDataSource db)
{
    /// <summary>How long one worker has the exclusive right to charge a booking.</summary>
    public const int LeaseSeconds = 30;

    private const string BookingColumns = "id, event_id, customer_id, amount_cents, status";

    public async Task InitializeAsync()
    {
        await using var connection = await db.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();

        // Both instances may start at once, and CREATE ... IF NOT EXISTS is not safe against that.
        await using var command = new NpgsqlCommand("""
            SELECT pg_advisory_xact_lock(7261001);

            CREATE TABLE IF NOT EXISTS events (
                id          uuid    PRIMARY KEY,
                name        text    NOT NULL,
                capacity    integer NOT NULL CHECK (capacity >= 0),
                price_cents bigint  NOT NULL CHECK (price_cents >= 0)
            );

            CREATE TABLE IF NOT EXISTS bookings (
                id              uuid        PRIMARY KEY,
                event_id        uuid        NOT NULL REFERENCES events (id),
                idempotency_key text        NOT NULL UNIQUE,
                customer_id     text        NOT NULL,
                amount_cents    bigint      NOT NULL,
                status          text        NOT NULL CHECK (status IN ('pending', 'confirmed', 'declined', 'sold_out')),
                charge_id       text        NULL,
                attempts        integer     NOT NULL DEFAULT 0,
                locked_until    timestamptz NULL,
                next_attempt_at timestamptz NOT NULL DEFAULT now() + interval '30 seconds',
                verify_at       timestamptz NULL
            );

            CREATE INDEX IF NOT EXISTS bookings_seats ON bookings (event_id) WHERE status IN ('pending', 'confirmed');
            CREATE INDEX IF NOT EXISTS bookings_pending ON bookings (next_attempt_at) WHERE status = 'pending';
            CREATE INDEX IF NOT EXISTS bookings_verify ON bookings (verify_at) WHERE verify_at IS NOT NULL;
            """, connection, transaction);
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

    public async Task<EventView?> GetEventAsync(Guid id)
    {
        await using var command = db.CreateCommand("""
            SELECT name, capacity, price_cents,
                   (SELECT count(*) FROM bookings WHERE event_id = events.id AND status = 'confirmed')
            FROM events WHERE id = @id
            """);
        command.Parameters.AddWithValue("id", id);
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync()
            ? new EventView(id.ToString(), reader.GetString(0), reader.GetInt32(1), reader.GetInt64(2), reader.GetInt64(3))
            : null;
    }

    public async Task<Booking?> FindByKeyAsync(string key)
    {
        await using var command = db.CreateCommand(
            $"SELECT {BookingColumns} FROM bookings WHERE idempotency_key = @key");
        command.Parameters.AddWithValue("key", key);
        return await ReadBookingAsync(command);
    }

    public async Task<Booking> GetAsync(Guid id)
    {
        await using var command = db.CreateCommand($"SELECT {BookingColumns} FROM bookings WHERE id = @id");
        command.Parameters.AddWithValue("id", id);
        return await ReadBookingAsync(command)
            ?? throw new InvalidOperationException($"Booking {id} does not exist.");
    }

    /// <summary>
    /// Records the first request for a key: a pending booking if a seat is free, otherwise sold out.
    /// Returns null for an unknown event.
    /// </summary>
    public async Task<Booking?> ReserveAsync(Guid eventId, string key, string customerId)
    {
        await using (var connection = await db.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            int capacity;
            long priceCents;

            // The row lock serialises reservations for one event, across both instances.
            await using (var lockEvent = new NpgsqlCommand(
                "SELECT capacity, price_cents FROM events WHERE id = @event FOR UPDATE", connection, transaction))
            {
                lockEvent.Parameters.AddWithValue("event", eventId);
                await using var reader = await lockEvent.ExecuteReaderAsync();
                if (!await reader.ReadAsync())
                {
                    return null;
                }

                capacity = reader.GetInt32(0);
                priceCents = reader.GetInt64(1);
            }

            await using var count = new NpgsqlCommand(
                "SELECT count(*) FROM bookings WHERE event_id = @event AND status IN ('pending', 'confirmed')",
                connection, transaction);
            count.Parameters.AddWithValue("event", eventId);
            var taken = (long)(await count.ExecuteScalarAsync())!;

            await using var insert = new NpgsqlCommand("""
                INSERT INTO bookings (id, event_id, idempotency_key, customer_id, amount_cents, status)
                VALUES (@id, @event, @key, @customer, @amount, @status)
                ON CONFLICT (idempotency_key) DO NOTHING
                """, connection, transaction);
            insert.Parameters.AddWithValue("id", Guid.NewGuid());
            insert.Parameters.AddWithValue("event", eventId);
            insert.Parameters.AddWithValue("key", key);
            insert.Parameters.AddWithValue("customer", customerId);
            insert.Parameters.AddWithValue("amount", priceCents);
            insert.Parameters.AddWithValue("status", taken < capacity ? BookingStatus.Pending : BookingStatus.SoldOut);
            await insert.ExecuteNonQueryAsync();
            await transaction.CommitAsync();
        }

        // Reads our row, or the one a concurrent request with the same key inserted first.
        return await FindByKeyAsync(key);
    }

    public async Task<bool> TryClaimAsync(Guid id)
    {
        await using var command = db.CreateCommand("""
            UPDATE bookings
            SET locked_until = now() + make_interval(secs => @lease), attempts = attempts + 1
            WHERE id = @id AND status = 'pending' AND (locked_until IS NULL OR locked_until < now())
            """);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("lease", (double)LeaseSeconds);
        return await command.ExecuteNonQueryAsync() == 1;
    }

    /// <summary>Gives up a claim without an outcome. The booking stays pending and keeps its seat.</summary>
    public async Task ReleaseAsync(Guid id)
    {
        await using var command = db.CreateCommand("""
            UPDATE bookings SET locked_until = NULL, next_attempt_at = now() + interval '30 seconds'
            WHERE id = @id AND status = 'pending'
            """);
        command.Parameters.AddWithValue("id", id);
        await command.ExecuteNonQueryAsync();
    }

    public async Task SettleAsync(Guid id, string status, string? chargeId)
    {
        // A decline after more than one attempt is double-checked later: an earlier attempt
        // whose answer we never saw could still take money at the provider.
        await using var command = db.CreateCommand("""
            UPDATE bookings
            SET status = @status,
                charge_id = @charge,
                locked_until = NULL,
                verify_at = CASE WHEN @status = 'declined' AND attempts > 1 THEN now() + interval '60 seconds' END
            WHERE id = @id AND status = 'pending'
            """);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("status", status);
        command.Parameters.Add(new NpgsqlParameter("charge", NpgsqlDbType.Text) { Value = (object?)chargeId ?? DBNull.Value });
        await command.ExecuteNonQueryAsync();
    }

    public async Task<List<Guid>> FindDuePendingAsync()
    {
        await using var command = db.CreateCommand("""
            SELECT id FROM bookings
            WHERE status = 'pending' AND next_attempt_at <= now() AND (locked_until IS NULL OR locked_until < now())
            ORDER BY next_attempt_at
            LIMIT 20
            """);
        return await ReadIdsAsync(command);
    }

    /// <summary>Takes declined bookings that are due for a check, so the other instance skips them.</summary>
    public async Task<List<Guid>> ClaimDueVerificationsAsync()
    {
        await using var command = db.CreateCommand("""
            UPDATE bookings SET verify_at = now() + interval '60 seconds'
            WHERE id IN (
                SELECT id FROM bookings WHERE verify_at <= now()
                ORDER BY verify_at LIMIT 20
                FOR UPDATE SKIP LOCKED)
            RETURNING id
            """);
        return await ReadIdsAsync(command);
    }

    public async Task MarkVerifiedAsync(Guid id)
    {
        await using var command = db.CreateCommand("UPDATE bookings SET verify_at = NULL WHERE id = @id");
        command.Parameters.AddWithValue("id", id);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<Booking?> ReadBookingAsync(NpgsqlCommand command)
    {
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync()
            ? new Booking(reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetInt64(3), reader.GetString(4))
            : null;
    }

    private static async Task<List<Guid>> ReadIdsAsync(NpgsqlCommand command)
    {
        var ids = new List<Guid>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            ids.Add(reader.GetGuid(0));
        }

        return ids;
    }
}
