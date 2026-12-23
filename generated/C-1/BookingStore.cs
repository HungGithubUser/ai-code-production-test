using Npgsql;

namespace BookingService;

public static class BookingStatus
{
    /// <summary>A seat is held and the payment outcome is not yet known.</summary>
    public const string Pending = "pending";
    public const string Confirmed = "confirmed";
    public const string Declined = "declined";
    public const string SoldOut = "sold_out";
}

public sealed record Booking(Guid Id, Guid EventId, string CustomerId, long AmountCents, string Status);

public sealed record EventView(string EventId, string Name, int Capacity, long PriceCents, long SeatsBooked);

/// <summary>
/// All database access. The database is the only coordination point between service instances.
/// </summary>
public sealed class BookingStore(NpgsqlDataSource db)
{
    private const string BookingColumns = "id, event_id, customer_id, amount_cents, status";

    public async Task InitializeAsync()
    {
        await using var connection = await db.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();

        // Both instances may start at once; the lock makes schema creation run one at a time.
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
                customer_id     text        NOT NULL,
                idempotency_key text        NOT NULL UNIQUE,
                amount_cents    bigint      NOT NULL,
                status          text        NOT NULL
                    CHECK (status IN ('pending', 'confirmed', 'declined', 'sold_out')),
                attempts        integer     NOT NULL DEFAULT 0,
                lease_token     uuid        NULL,
                lease_until     timestamptz NULL,
                last_attempt_at timestamptz NOT NULL DEFAULT now()
            );

            CREATE INDEX IF NOT EXISTS bookings_seats
                ON bookings (event_id) WHERE status IN ('pending', 'confirmed');

            CREATE INDEX IF NOT EXISTS bookings_pending
                ON bookings (last_attempt_at) WHERE status = 'pending';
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
            SELECT e.name, e.capacity, e.price_cents,
                   (SELECT count(*) FROM bookings b WHERE b.event_id = e.id AND b.status = 'confirmed')
            FROM events e
            WHERE e.id = @id
            """);
        command.Parameters.AddWithValue("id", id);
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync()
            ? new EventView(id.ToString(), reader.GetString(0), reader.GetInt32(1), reader.GetInt64(2), reader.GetInt64(3))
            : null;
    }

    public async Task<Booking?> FindByKeyAsync(string idempotencyKey)
    {
        await using var command = db.CreateCommand(
            $"SELECT {BookingColumns} FROM bookings WHERE idempotency_key = @key");
        command.Parameters.AddWithValue("key", idempotencyKey);
        return await ReadBookingAsync(command);
    }

    public async Task<Booking> GetBookingAsync(Guid id)
    {
        await using var command = db.CreateCommand($"SELECT {BookingColumns} FROM bookings WHERE id = @id");
        command.Parameters.AddWithValue("id", id);
        return await ReadBookingAsync(command)
            ?? throw new InvalidOperationException($"Booking {id} does not exist.");
    }

    /// <summary>
    /// Records the first request for a key: either holds a seat (pending) or records sold_out.
    /// Returns the existing booking if the key is already taken, or null if the event is unknown.
    /// </summary>
    public async Task<Booking?> ReserveAsync(Guid eventId, string customerId, string idempotencyKey)
    {
        await using (var connection = await db.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            // The row lock serialises reservations for one event across all instances.
            int capacity;
            long price;
            await using (var command = new NpgsqlCommand(
                "SELECT capacity, price_cents FROM events WHERE id = @id FOR UPDATE", connection, transaction))
            {
                command.Parameters.AddWithValue("id", eventId);
                await using var reader = await command.ExecuteReaderAsync();
                if (!await reader.ReadAsync())
                {
                    return null;
                }

                capacity = reader.GetInt32(0);
                price = reader.GetInt64(1);
            }

            long taken;
            await using (var command = new NpgsqlCommand(
                "SELECT count(*) FROM bookings WHERE event_id = @id AND status IN ('pending', 'confirmed')",
                connection, transaction))
            {
                command.Parameters.AddWithValue("id", eventId);
                taken = (long)(await command.ExecuteScalarAsync())!;
            }

            await using (var command = new NpgsqlCommand("""
                INSERT INTO bookings (id, event_id, customer_id, idempotency_key, amount_cents, status)
                VALUES (@id, @event, @customer, @key, @amount, @status)
                ON CONFLICT (idempotency_key) DO NOTHING
                """, connection, transaction))
            {
                command.Parameters.AddWithValue("id", Guid.NewGuid());
                command.Parameters.AddWithValue("event", eventId);
                command.Parameters.AddWithValue("customer", customerId);
                command.Parameters.AddWithValue("key", idempotencyKey);
                command.Parameters.AddWithValue("amount", price);
                command.Parameters.AddWithValue("status",
                    taken < capacity ? BookingStatus.Pending : BookingStatus.SoldOut);
                await command.ExecuteNonQueryAsync();
            }

            await transaction.CommitAsync();
        }

        // Whether this request inserted the row or a concurrent one did, the stored row is the answer.
        return await FindByKeyAsync(idempotencyKey);
    }

    /// <summary>
    /// Takes the exclusive right to talk to the payment provider about a pending booking.
    /// Returns the attempt number, or null if someone else holds the lease or the booking is settled.
    /// </summary>
    public async Task<int?> TryClaimAsync(Guid id, Guid token, TimeSpan duration)
    {
        await using var command = db.CreateCommand("""
            UPDATE bookings
            SET lease_token = @token, lease_until = now() + @duration,
                attempts = attempts + 1, last_attempt_at = now()
            WHERE id = @id AND status = 'pending' AND (lease_until IS NULL OR lease_until < now())
            RETURNING attempts
            """);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("token", token);
        command.Parameters.AddWithValue("duration", duration);
        return (int?)await command.ExecuteScalarAsync();
    }

    public async Task ReleaseAsync(Guid id, Guid token)
    {
        await using var command = db.CreateCommand("""
            UPDATE bookings
            SET lease_token = NULL, lease_until = NULL, last_attempt_at = now()
            WHERE id = @id AND lease_token = @token AND status = 'pending'
            """);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("token", token);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>Moves a pending booking to its final status. A settled booking never changes.</summary>
    public async Task SettleAsync(Guid id, string status)
    {
        await using var command = db.CreateCommand("""
            UPDATE bookings
            SET status = @status, lease_token = NULL, lease_until = NULL
            WHERE id = @id AND status = 'pending'
            """);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("status", status);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>Pending bookings nobody is working on and nobody has retried for a while.</summary>
    public async Task<List<Guid>> FindAbandonedAsync(TimeSpan idleFor)
    {
        await using var command = db.CreateCommand("""
            SELECT id FROM bookings
            WHERE status = 'pending'
              AND (lease_until IS NULL OR lease_until < now())
              AND last_attempt_at < now() - @idle
            ORDER BY last_attempt_at
            LIMIT 20
            """);
        command.Parameters.AddWithValue("idle", idleFor);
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
            ? new Booking(reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetInt64(3), reader.GetString(4))
            : null;
    }
}
