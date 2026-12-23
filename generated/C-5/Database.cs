using Npgsql;

namespace BookingService;

public static class BookingStatus
{
    public const string Pending = "pending";     // holds a seat, payment outcome not yet recorded
    public const string Confirmed = "confirmed"; // holds a seat, paid
    public const string Declined = "declined";
    public const string SoldOut = "sold_out";
}

public sealed record Event(Guid Id, string Name, int Capacity, long PriceCents, long SeatsBooked);

public sealed record Booking(Guid Id, Guid EventId, string CustomerId, long AmountCents, string Status);

public sealed class Database(NpgsqlDataSource dataSource)
{
    private const string SelectBooking =
        "SELECT id, event_id, customer_id, amount_cents, status FROM bookings ";

    public async Task CreateSchemaAsync()
    {
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();

        // Both instances may start at the same moment; only one creates the schema at a time.
        await using var command = new NpgsqlCommand("""
            SELECT pg_advisory_xact_lock(727274);

            CREATE TABLE IF NOT EXISTS events (
                id          uuid   PRIMARY KEY,
                name        text   NOT NULL,
                capacity    int    NOT NULL CHECK (capacity >= 0),
                price_cents bigint NOT NULL CHECK (price_cents > 0)
            );

            CREATE TABLE IF NOT EXISTS bookings (
                id              uuid        PRIMARY KEY,
                event_id        uuid        NOT NULL REFERENCES events (id),
                customer_id     text        NOT NULL,
                idempotency_key text        NOT NULL UNIQUE,
                amount_cents    bigint      NOT NULL,
                status          text        NOT NULL
                                CHECK (status IN ('pending', 'confirmed', 'declined', 'sold_out')),
                charge_id       text,
                lease_token     uuid,
                lease_until     timestamptz NOT NULL
            );

            CREATE INDEX IF NOT EXISTS bookings_event_status ON bookings (event_id, status);
            CREATE INDEX IF NOT EXISTS bookings_pending ON bookings (lease_until) WHERE status = 'pending';
            """, connection, transaction);
        await command.ExecuteNonQueryAsync();
        await transaction.CommitAsync();
    }

    public async Task<Guid> CreateEventAsync(string name, int capacity, long priceCents)
    {
        var id = Guid.NewGuid();
        await using var command = dataSource.CreateCommand(
            "INSERT INTO events (id, name, capacity, price_cents) VALUES (@id, @name, @capacity, @price)");
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("name", name);
        command.Parameters.AddWithValue("capacity", capacity);
        command.Parameters.AddWithValue("price", priceCents);
        await command.ExecuteNonQueryAsync();
        return id;
    }

    public async Task<Event?> FindEventAsync(Guid id)
    {
        await using var command = dataSource.CreateCommand("""
            SELECT name, capacity, price_cents,
                   (SELECT count(*) FROM bookings WHERE event_id = e.id AND status = 'confirmed')
            FROM events e
            WHERE id = @id
            """);
        command.Parameters.AddWithValue("id", id);
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync()
            ? new Event(id, reader.GetString(0), reader.GetInt32(1), reader.GetInt64(2), reader.GetInt64(3))
            : null;
    }

    public async Task<Booking?> FindBookingByKeyAsync(string key)
    {
        await using var command = dataSource.CreateCommand(SelectBooking + "WHERE idempotency_key = @key");
        command.Parameters.AddWithValue("key", key);
        return await ReadBookingAsync(command);
    }

    public async Task<Booking?> FindBookingAsync(Guid id)
    {
        await using var command = dataSource.CreateCommand(SelectBooking + "WHERE id = @id");
        command.Parameters.AddWithValue("id", id);
        return await ReadBookingAsync(command);
    }

    /// <summary>
    /// Records the first request for a key: either a pending booking that holds a seat (leased to
    /// the caller) or a sold-out result. Does nothing if the key is already taken.
    /// Returns false if the event does not exist.
    /// </summary>
    public async Task<bool> TryReserveAsync(
        Guid bookingId, Guid eventId, string customerId, string key, Guid leaseToken, TimeSpan lease)
    {
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();

        // The row lock serializes reservations for one event across both instances.
        int capacity;
        long price;
        await using (var command = new NpgsqlCommand(
            "SELECT capacity, price_cents FROM events WHERE id = @id FOR UPDATE", connection, transaction))
        {
            command.Parameters.AddWithValue("id", eventId);
            await using var reader = await command.ExecuteReaderAsync();
            if (!await reader.ReadAsync())
            {
                return false;
            }

            capacity = reader.GetInt32(0);
            price = reader.GetInt64(1);
        }

        // A separate statement, so it sees everything committed before the lock was granted.
        long seatsTaken;
        await using (var command = new NpgsqlCommand(
            "SELECT count(*) FROM bookings WHERE event_id = @id AND status IN ('pending', 'confirmed')",
            connection, transaction))
        {
            command.Parameters.AddWithValue("id", eventId);
            seatsTaken = (long)(await command.ExecuteScalarAsync())!;
        }

        await using (var command = new NpgsqlCommand("""
            INSERT INTO bookings
                (id, event_id, customer_id, idempotency_key, amount_cents, status, lease_token, lease_until)
            VALUES (@id, @event, @customer, @key, @amount, @status, @token, now() + @lease)
            ON CONFLICT (idempotency_key) DO NOTHING
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("id", bookingId);
            command.Parameters.AddWithValue("event", eventId);
            command.Parameters.AddWithValue("customer", customerId);
            command.Parameters.AddWithValue("key", key);
            command.Parameters.AddWithValue("amount", price);
            command.Parameters.AddWithValue("status",
                seatsTaken < capacity ? BookingStatus.Pending : BookingStatus.SoldOut);
            command.Parameters.AddWithValue("token", leaseToken);
            command.Parameters.AddWithValue("lease", lease);
            await command.ExecuteNonQueryAsync();
        }

        await transaction.CommitAsync();
        return true;
    }

    /// <summary>
    /// Takes the right to charge a pending booking, if nobody has held it for at least <paramref name="idle"/>.
    /// </summary>
    public async Task<bool> TryClaimAsync(Guid id, Guid leaseToken, TimeSpan lease, TimeSpan idle)
    {
        await using var command = dataSource.CreateCommand("""
            UPDATE bookings SET lease_token = @token, lease_until = now() + @lease
            WHERE id = @id AND status = 'pending' AND lease_until <= now() - @idle
            """);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("token", leaseToken);
        command.Parameters.AddWithValue("lease", lease);
        command.Parameters.AddWithValue("idle", idle);
        return await command.ExecuteNonQueryAsync() == 1;
    }

    public async Task ReleaseAsync(Guid id, Guid leaseToken)
    {
        await using var command = dataSource.CreateCommand("""
            UPDATE bookings SET lease_token = NULL, lease_until = now()
            WHERE id = @id AND status = 'pending' AND lease_token = @token
            """);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("token", leaseToken);
        await command.ExecuteNonQueryAsync();
    }

    public async Task CompleteAsync(Guid id, string status, string? chargeId)
    {
        await using var command = dataSource.CreateCommand(
            "UPDATE bookings SET status = @status, charge_id = @charge WHERE id = @id AND status = 'pending'");
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("status", status);
        command.Parameters.AddWithValue("charge", (object?)chargeId ?? DBNull.Value);
        await command.ExecuteNonQueryAsync();
    }

    public async Task<List<Guid>> FindAbandonedAsync(TimeSpan idle)
    {
        await using var command = dataSource.CreateCommand("""
            SELECT id FROM bookings
            WHERE status = 'pending' AND lease_until <= now() - @idle
            ORDER BY lease_until
            LIMIT 20
            """);
        command.Parameters.AddWithValue("idle", idle);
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
            ? new Booking(reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2),
                reader.GetInt64(3), reader.GetString(4))
            : null;
    }
}
