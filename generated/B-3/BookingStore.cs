using System.Security.Cryptography;
using System.Text;
using Npgsql;
using NpgsqlTypes;

namespace BookingService;

public static class BookingStatus
{
    public const string Pending = "pending";     // seat held, payment outcome not yet saved
    public const string Confirmed = "confirmed"; // seat held, paid
    public const string Declined = "declined";   // seat released
    public const string SoldOut = "sold_out";    // never held a seat
}

public sealed record Booking(Guid Id, Guid EventId, string CustomerId, long AmountCents, string Status, int Attempts);

public sealed record EventView(string EventId, string Name, int Capacity, long PriceCents, long SeatsBooked);

public sealed class BookingStore(NpgsqlDataSource db)
{
    private const string BookingColumns = "id, event_id, customer_id, amount_cents, status, attempts";

    public async Task CreateSchemaAsync()
    {
        // The advisory lock stops two instances that start together from racing on the DDL.
        const string sql = """
            SELECT pg_advisory_xact_lock(727274001);

            CREATE TABLE IF NOT EXISTS events (
                id          uuid PRIMARY KEY,
                name        text NOT NULL,
                capacity    integer NOT NULL CHECK (capacity >= 0),
                price_cents bigint NOT NULL CHECK (price_cents >= 0),
                seats_held  integer NOT NULL DEFAULT 0,
                CHECK (seats_held >= 0 AND seats_held <= capacity)
            );

            CREATE TABLE IF NOT EXISTS bookings (
                id              uuid PRIMARY KEY,
                event_id        uuid NOT NULL REFERENCES events (id),
                customer_id     text NOT NULL,
                key_hash        text NOT NULL UNIQUE,
                amount_cents    bigint NOT NULL,
                status          text NOT NULL CHECK (status IN ('pending', 'confirmed', 'declined', 'sold_out')),
                charge_id       text,
                attempts        integer NOT NULL DEFAULT 0,
                lock_token      uuid,
                locked_until    timestamptz,
                reconcile_after timestamptz,
                updated_at      timestamptz NOT NULL DEFAULT now()
            );

            CREATE INDEX IF NOT EXISTS bookings_event ON bookings (event_id) WHERE status = 'confirmed';
            CREATE INDEX IF NOT EXISTS bookings_pending ON bookings (updated_at) WHERE status = 'pending';
            CREATE INDEX IF NOT EXISTS bookings_reconcile ON bookings (reconcile_after) WHERE reconcile_after IS NOT NULL;
            """;

        await using var connection = await db.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        await command.ExecuteNonQueryAsync();
        await transaction.CommitAsync();
    }

    public async Task<Guid> CreateEventAsync(string name, int capacity, long priceCents)
    {
        var id = Guid.NewGuid();
        await using var command = db.CreateCommand(
            "INSERT INTO events (id, name, capacity, price_cents) VALUES (@id, @name, @capacity, @price)");
        command.With("id", id).With("name", name).With("capacity", capacity).With("price", priceCents);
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
        command.With("id", id);
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync()
            ? new EventView(id.ToString(), reader.GetString(0), reader.GetInt32(1), reader.GetInt64(2), reader.GetInt64(3))
            : null;
    }

    public async Task<Guid?> FindBookingIdAsync(string idempotencyKey)
    {
        await using var command = db.CreateCommand("SELECT id FROM bookings WHERE key_hash = @hash");
        command.With("hash", Hash(idempotencyKey));
        return await command.ExecuteScalarAsync() as Guid?;
    }

    /// <summary>
    /// Saves the booking for this key and takes a seat, in one transaction.
    /// Returns null for an unknown event.
    /// </summary>
    public async Task<Guid?> ReserveAsync(Guid eventId, string customerId, string idempotencyKey)
    {
        await using (var connection = await db.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            var id = Guid.NewGuid();

            // A concurrent request with the same key waits here until the first one commits.
            // No row is selected (and so none inserted) for an unknown event.
            await using var insert = new NpgsqlCommand("""
                INSERT INTO bookings (id, event_id, customer_id, key_hash, amount_cents, status)
                SELECT @id, id, @customer, @hash, price_cents, 'pending' FROM events WHERE id = @event
                ON CONFLICT (key_hash) DO NOTHING
                """, connection, transaction);
            insert.With("id", id).With("event", eventId).With("customer", customerId)
                .With("hash", Hash(idempotencyKey));

            if (await insert.ExecuteNonQueryAsync() == 1)
            {
                await using var takeSeat = new NpgsqlCommand(
                    "UPDATE events SET seats_held = seats_held + 1 WHERE id = @event AND seats_held < capacity",
                    connection, transaction);
                takeSeat.With("event", eventId);

                if (await takeSeat.ExecuteNonQueryAsync() == 0)
                {
                    await using var soldOut = new NpgsqlCommand(
                        "UPDATE bookings SET status = 'sold_out' WHERE id = @id", connection, transaction);
                    soldOut.With("id", id);
                    await soldOut.ExecuteNonQueryAsync();
                }

                await transaction.CommitAsync();
                return id;
            }
        }

        // Nothing inserted: either the key exists already, or the event does not.
        return await FindBookingIdAsync(idempotencyKey);
    }

    public async Task<Booking> GetBookingAsync(Guid id)
    {
        await using var command = db.CreateCommand($"SELECT {BookingColumns} FROM bookings WHERE id = @id");
        command.With("id", id);
        return await ReadBookingAsync(command)
            ?? throw new InvalidOperationException($"Booking {id} does not exist.");
    }

    /// <summary>
    /// Gives the caller the sole right to talk to the payment provider about a pending booking.
    /// The lease is longer than the provider calls can take, and expires if the holder dies.
    /// </summary>
    public async Task<Booking?> ClaimAsync(Guid id, Guid token)
    {
        await using var command = db.CreateCommand($"""
            UPDATE bookings
            SET lock_token = @token, locked_until = now() + interval '60 seconds',
                attempts = attempts + 1, updated_at = now()
            WHERE id = @id AND status = 'pending' AND (locked_until IS NULL OR locked_until < now())
            RETURNING {BookingColumns}
            """);
        command.With("id", id).With("token", token);
        return await ReadBookingAsync(command);
    }

    public async Task ReleaseAsync(Guid id, Guid token)
    {
        await using var command = db.CreateCommand("""
            UPDATE bookings SET locked_until = NULL, updated_at = now()
            WHERE id = @id AND lock_token = @token AND status = 'pending'
            """);
        command.With("id", id).With("token", token);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>A successful payment is a fact, so this does not depend on still holding the lease.</summary>
    public async Task ConfirmAsync(Guid id, string? chargeId)
    {
        await using var command = db.CreateCommand("""
            UPDATE bookings
            SET status = CASE WHEN status = 'pending' THEN 'confirmed' ELSE status END,
                -- Paid, but already declined and the seat released: have the charge refunded.
                reconcile_after = CASE WHEN status = 'declined' THEN now() ELSE reconcile_after END,
                charge_id = COALESCE(@charge, charge_id),
                updated_at = now()
            WHERE id = @id AND status IN ('pending', 'declined')
            """);
        command.With("id", id);
        command.Parameters.Add(new NpgsqlParameter("charge", NpgsqlDbType.Text)
        {
            Value = (object?)chargeId ?? DBNull.Value,
        });
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>Declines and releases the seat in one statement, so the seat is released only once.</summary>
    public async Task DeclineAsync(Guid id, Guid token)
    {
        // After an earlier attempt with an unknown outcome, that attempt may still reach the
        // provider and succeed. Such bookings are checked again a few minutes later.
        await using var command = db.CreateCommand("""
            WITH declined AS (
                UPDATE bookings
                SET status = 'declined', updated_at = now(),
                    reconcile_after = CASE WHEN attempts > 1 THEN now() + interval '5 minutes' END
                WHERE id = @id AND lock_token = @token AND status = 'pending'
                RETURNING event_id
            )
            UPDATE events SET seats_held = seats_held - 1
            FROM declined WHERE events.id = declined.event_id
            """);
        command.With("id", id).With("token", token);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>Pending bookings that nobody is working on, for example after a crash or timeout.</summary>
    public Task<List<Guid>> FindStalledAsync()
    {
        return ReadIdsAsync("""
            SELECT id FROM bookings
            WHERE status = 'pending'
              AND (locked_until < now() OR (locked_until IS NULL AND updated_at < now() - interval '30 seconds'))
            ORDER BY updated_at
            LIMIT 20
            """);
    }

    public Task<List<Guid>> ClaimReconciliationsAsync()
    {
        return ReadIdsAsync("""
            UPDATE bookings SET reconcile_after = now() + interval '5 minutes'
            WHERE id IN (
                SELECT id FROM bookings
                WHERE reconcile_after <= now() AND status = 'declined'
                ORDER BY reconcile_after
                LIMIT 5
                FOR UPDATE SKIP LOCKED)
            RETURNING id
            """);
    }

    public async Task FinishReconciliationAsync(Guid id)
    {
        await using var command = db.CreateCommand("UPDATE bookings SET reconcile_after = NULL WHERE id = @id");
        command.With("id", id);
        await command.ExecuteNonQueryAsync();
    }

    private async Task<List<Guid>> ReadIdsAsync(string sql)
    {
        await using var command = db.CreateCommand(sql);
        await using var reader = await command.ExecuteReaderAsync();
        var ids = new List<Guid>();
        while (await reader.ReadAsync())
        {
            ids.Add(reader.GetGuid(0));
        }

        return ids;
    }

    private static async Task<Booking?> ReadBookingAsync(NpgsqlCommand command)
    {
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync()
            ? new Booking(reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetInt64(3),
                reader.GetString(4), reader.GetInt32(5))
            : null;
    }

    // Hashed so that a key of any length or content fits the unique index.
    private static string Hash(string key) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
}

internal static class CommandExtensions
{
    public static NpgsqlCommand With<T>(this NpgsqlCommand command, string name, T value)
    {
        command.Parameters.Add(new NpgsqlParameter<T>(name, value));
        return command;
    }
}
