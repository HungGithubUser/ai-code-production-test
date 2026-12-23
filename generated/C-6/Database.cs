using Npgsql;

namespace BookingService;

public sealed record EventView(string EventId, string Name, int Capacity, long PriceCents, long SeatsBooked);

public sealed record Booking(string Id, string EventId, string CustomerId, long AmountCents, string Status);

/// <summary>Values of bookings.status. Pending and confirmed bookings hold a seat.</summary>
public static class BookingStatus
{
    public const string Pending = "pending";     // seat held, payment outcome not yet known
    public const string Confirmed = "confirmed"; // payment succeeded
    public const string Declined = "declined";   // payment declined, no seat
    public const string SoldOut = "sold_out";    // no seat was free, never charged
}

public sealed class Database(NpgsqlDataSource dataSource)
{
    private const string BookingColumns = "id, event_id, customer_id, amount_cents, status";

    public async Task InitializeAsync()
    {
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();

        // Both instances may start at once; the lock makes them create the schema one at a time.
        await using var command = new NpgsqlCommand("""
            SELECT pg_advisory_xact_lock(727274001);

            CREATE TABLE IF NOT EXISTS events (
                id          text PRIMARY KEY,
                name        text NOT NULL,
                capacity    integer NOT NULL CHECK (capacity >= 0),
                price_cents bigint NOT NULL CHECK (price_cents >= 0)
            );

            CREATE TABLE IF NOT EXISTS bookings (
                id              text PRIMARY KEY,
                idempotency_key text NOT NULL UNIQUE,
                event_id        text NOT NULL REFERENCES events (id),
                customer_id     text NOT NULL,
                amount_cents    bigint NOT NULL,
                status          text NOT NULL CHECK (status IN ('pending', 'confirmed', 'declined', 'sold_out')),
                lease_token     uuid,
                lease_until     timestamptz,
                retry_after     timestamptz NOT NULL DEFAULT now() + interval '30 seconds'
            );

            CREATE INDEX IF NOT EXISTS bookings_event_status ON bookings (event_id, status);
            CREATE INDEX IF NOT EXISTS bookings_pending ON bookings (retry_after) WHERE status = 'pending';
            """, connection, transaction);
        await command.ExecuteNonQueryAsync();
        await transaction.CommitAsync();
    }

    public async Task<string> CreateEventAsync(string name, int capacity, long priceCents)
    {
        var id = Guid.NewGuid().ToString("N");
        await ExecuteAsync(
            "INSERT INTO events (id, name, capacity, price_cents) VALUES (@id, @name, @capacity, @price)",
            ("id", id), ("name", name), ("capacity", capacity), ("price", priceCents));
        return id;
    }

    public async Task<EventView?> GetEventAsync(string eventId)
    {
        await using var command = dataSource.CreateCommand("""
            SELECT e.id, e.name, e.capacity, e.price_cents,
                   (SELECT count(*) FROM bookings b WHERE b.event_id = e.id AND b.status = 'confirmed')
            FROM events e
            WHERE e.id = @id
            """);
        command.Parameters.AddWithValue("id", eventId);
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync()
            ? new EventView(reader.GetString(0), reader.GetString(1), reader.GetInt32(2), reader.GetInt64(3), reader.GetInt64(4))
            : null;
    }

    /// <summary>
    /// Returns the booking already stored under this key, or creates one: pending if a seat
    /// could be held, sold_out otherwise. Returns null if the event does not exist.
    /// </summary>
    public async Task<Booking?> ReserveAsync(string idempotencyKey, string eventId, string customerId)
    {
        if (await FindByKeyAsync(idempotencyKey) is { } earlier)
            return earlier;

        await using (var connection = await dataSource.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            int capacity;
            long priceCents;

            // The row lock serialises seat allocation per event, across both instances.
            await using (var lockEvent = new NpgsqlCommand(
                "SELECT capacity, price_cents FROM events WHERE id = @id FOR NO KEY UPDATE", connection, transaction))
            {
                lockEvent.Parameters.AddWithValue("id", eventId);
                await using var reader = await lockEvent.ExecuteReaderAsync();
                if (!await reader.ReadAsync())
                    return null;
                capacity = reader.GetInt32(0);
                priceCents = reader.GetInt64(1);
            }

            // A separate statement, so it sees everything committed before the lock was granted.
            // If another request with this key got here first, ON CONFLICT leaves its row alone.
            await using var insert = new NpgsqlCommand("""
                INSERT INTO bookings (id, idempotency_key, event_id, customer_id, amount_cents, status)
                SELECT @id, @key, @event, @customer, @amount,
                       CASE WHEN count(*) < @capacity THEN 'pending' ELSE 'sold_out' END
                FROM bookings
                WHERE event_id = @event AND status IN ('pending', 'confirmed')
                ON CONFLICT (idempotency_key) DO NOTHING
                """, connection, transaction);
            insert.Parameters.AddWithValue("id", Guid.NewGuid().ToString("N"));
            insert.Parameters.AddWithValue("key", idempotencyKey);
            insert.Parameters.AddWithValue("event", eventId);
            insert.Parameters.AddWithValue("customer", customerId);
            insert.Parameters.AddWithValue("amount", priceCents);
            insert.Parameters.AddWithValue("capacity", capacity);
            await insert.ExecuteNonQueryAsync();
            await transaction.CommitAsync();
        }

        return await FindByKeyAsync(idempotencyKey)
            ?? throw new InvalidOperationException("Booking missing after insert.");
    }

    public async Task<Booking> GetBookingAsync(string id) =>
        await QueryBookingAsync($"SELECT {BookingColumns} FROM bookings WHERE id = @value", id)
        ?? throw new InvalidOperationException($"Booking {id} not found.");

    private Task<Booking?> FindByKeyAsync(string key) =>
        QueryBookingAsync($"SELECT {BookingColumns} FROM bookings WHERE idempotency_key = @value", key);

    /// <summary>Takes the exclusive right to charge a pending booking. Null if someone else has it.</summary>
    public async Task<Guid?> TryClaimAsync(string id)
    {
        var token = Guid.NewGuid();
        var rows = await ExecuteAsync("""
            UPDATE bookings SET lease_token = @token, lease_until = now() + interval '20 seconds'
            WHERE id = @id AND status = 'pending' AND (lease_until IS NULL OR lease_until < now())
            """, ("id", id), ("token", token));
        return rows == 1 ? token : null;
    }

    // A successful charge is recorded even if the lease has expired: the money has been taken.
    public Task ConfirmAsync(string id) => ExecuteAsync(
        "UPDATE bookings SET status = 'confirmed', lease_token = NULL, lease_until = NULL WHERE id = @id AND status = 'pending'",
        ("id", id));

    // Only the current lease holder may free the seat.
    public Task DeclineAsync(string id, Guid token) => ExecuteAsync("""
        UPDATE bookings SET status = 'declined', lease_token = NULL, lease_until = NULL
        WHERE id = @id AND status = 'pending' AND lease_token = @token
        """, ("id", id), ("token", token));

    /// <summary>Outcome unknown: the booking stays pending and keeps its seat.</summary>
    public Task ReleaseClaimAsync(string id, Guid token) => ExecuteAsync("""
        UPDATE bookings SET lease_token = NULL, lease_until = NULL, retry_after = now() + interval '30 seconds'
        WHERE id = @id AND status = 'pending' AND lease_token = @token
        """, ("id", id), ("token", token));

    public async Task<List<string>> GetStalePendingAsync()
    {
        await using var command = dataSource.CreateCommand("""
            SELECT id FROM bookings
            WHERE status = 'pending' AND retry_after < now() AND (lease_until IS NULL OR lease_until < now())
            ORDER BY retry_after
            LIMIT 10
            """);
        await using var reader = await command.ExecuteReaderAsync();
        var ids = new List<string>();
        while (await reader.ReadAsync())
            ids.Add(reader.GetString(0));
        return ids;
    }

    private async Task<Booking?> QueryBookingAsync(string sql, string value)
    {
        await using var command = dataSource.CreateCommand(sql);
        command.Parameters.AddWithValue("value", value);
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync()
            ? new Booking(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetInt64(3), reader.GetString(4))
            : null;
    }

    private async Task<int> ExecuteAsync(string sql, params (string Name, object Value)[] parameters)
    {
        await using var command = dataSource.CreateCommand(sql);
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value);
        return await command.ExecuteNonQueryAsync();
    }
}
