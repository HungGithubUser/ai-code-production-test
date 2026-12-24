using Npgsql;

namespace BookingService;

public static class BookingState
{
    public const string Pending = "pending"; // holds a seat, payment outcome not yet known
    public const string Confirmed = "confirmed";
    public const string Declined = "declined";
    public const string SoldOut = "sold_out";
    public const string EventNotFound = "event_not_found";
}

public sealed record Booking(
    string Id, string EventId, string CustomerId, long AmountCents, string State, int PaymentAttempt);

public sealed record EventView(string EventId, string Name, int Capacity, long PriceCents, int SeatsBooked);

public sealed class Database(NpgsqlDataSource dataSource)
{
    private const string BookingColumns = "id, event_id, customer_id, amount_cents, state, payment_attempt";

    public async Task InitializeAsync()
    {
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();

        // The advisory lock stops two starting instances from creating the schema at the same time.
        await using var command = new NpgsqlCommand(
            """
            SELECT pg_advisory_xact_lock(727274001);

            CREATE TABLE IF NOT EXISTS events (
                id          text PRIMARY KEY,
                name        text NOT NULL,
                capacity    integer NOT NULL CHECK (capacity >= 0),
                price_cents bigint NOT NULL CHECK (price_cents >= 0)
            );

            -- One row per idempotency key. event_id has no foreign key because
            -- the answer "unknown event" is remembered too.
            CREATE TABLE IF NOT EXISTS bookings (
                id              text PRIMARY KEY,
                idempotency_key text NOT NULL UNIQUE,
                event_id        text NOT NULL,
                customer_id     text NOT NULL,
                amount_cents    bigint NOT NULL,
                state           text NOT NULL,
                payment_attempt integer NOT NULL DEFAULT 1,
                charge_id       text,
                lease_token     uuid,
                lease_until     timestamptz,
                next_retry_at   timestamptz NOT NULL DEFAULT now() + interval '30 seconds',
                created_at      timestamptz NOT NULL DEFAULT now()
            );

            CREATE INDEX IF NOT EXISTS bookings_event_state ON bookings (event_id, state);
            CREATE INDEX IF NOT EXISTS bookings_pending ON bookings (next_retry_at) WHERE state = 'pending';
            """, connection, transaction);
        await command.ExecuteNonQueryAsync();
        await transaction.CommitAsync();
    }

    public async Task<string> CreateEventAsync(string name, int capacity, long priceCents)
    {
        var id = Guid.NewGuid().ToString("N");
        await using var command = dataSource.CreateCommand(
            "INSERT INTO events (id, name, capacity, price_cents) VALUES (@id, @name, @capacity, @price)");
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("name", name);
        command.Parameters.AddWithValue("capacity", capacity);
        command.Parameters.AddWithValue("price", priceCents);
        await command.ExecuteNonQueryAsync();
        return id;
    }

    public async Task<EventView?> GetEventAsync(string eventId)
    {
        await using var command = dataSource.CreateCommand(
            """
            SELECT e.name, e.capacity, e.price_cents,
                   (SELECT count(*) FROM bookings b WHERE b.event_id = e.id AND b.state = 'confirmed')::integer
            FROM events e WHERE e.id = @id
            """);
        command.Parameters.AddWithValue("id", eventId);
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync()
            ? new EventView(eventId, reader.GetString(0), reader.GetInt32(1), reader.GetInt64(2), reader.GetInt32(3))
            : null;
    }

    public async Task<Booking?> FindByKeyAsync(string idempotencyKey)
    {
        await using var connection = await dataSource.OpenConnectionAsync();
        return await FindByKeyAsync(connection, idempotencyKey);
    }

    /// <summary>
    /// Returns the booking for this key, creating it if needed. A new booking is either pending (with a
    /// seat held) or already final. Returns null, and records nothing, when the remaining seats are all
    /// held by unfinished payments: those seats may still become free.
    /// </summary>
    public async Task<Booking?> ReserveAsync(string idempotencyKey, string eventId, string customerId)
    {
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();

        // Locking the event row serialises all seat decisions for one event, across instances.
        int? capacity = null;
        long price = 0;
        await using (var command = new NpgsqlCommand(
            "SELECT capacity, price_cents FROM events WHERE id = @id FOR UPDATE", connection, transaction))
        {
            command.Parameters.AddWithValue("id", eventId);
            await using var reader = await command.ExecuteReaderAsync();
            if (await reader.ReadAsync())
            {
                capacity = reader.GetInt32(0);
                price = reader.GetInt64(1);
            }
        }

        // Checked after the lock: a concurrent request with this key may just have taken the last seat.
        var existing = await FindByKeyAsync(connection, idempotencyKey);
        if (existing is not null)
        {
            return existing;
        }

        var state = BookingState.EventNotFound;
        if (capacity is not null)
        {
            await using var command = new NpgsqlCommand(
                """
                SELECT count(*) FILTER (WHERE state = 'confirmed'), count(*) FILTER (WHERE state = 'pending')
                FROM bookings WHERE event_id = @id
                """, connection, transaction);
            command.Parameters.AddWithValue("id", eventId);
            await using var reader = await command.ExecuteReaderAsync();
            await reader.ReadAsync();
            var confirmed = reader.GetInt64(0);
            var pending = reader.GetInt64(1);

            if (confirmed >= capacity)
            {
                state = BookingState.SoldOut;
            }
            else if (confirmed + pending >= capacity)
            {
                return null;
            }
            else
            {
                state = BookingState.Pending;
            }
        }

        await using (var command = new NpgsqlCommand(
            """
            INSERT INTO bookings (id, idempotency_key, event_id, customer_id, amount_cents, state)
            VALUES (@id, @key, @event, @customer, @amount, @state)
            ON CONFLICT (idempotency_key) DO NOTHING
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("id", Guid.NewGuid().ToString("N"));
            command.Parameters.AddWithValue("key", idempotencyKey);
            command.Parameters.AddWithValue("event", eventId);
            command.Parameters.AddWithValue("customer", customerId);
            command.Parameters.AddWithValue("amount", price);
            command.Parameters.AddWithValue("state", state);
            await command.ExecuteNonQueryAsync();
        }

        await transaction.CommitAsync();
        // Same connection: taking a second one while holding this one could exhaust the pool.
        return await FindByKeyAsync(connection, idempotencyKey);
    }

    /// <summary>
    /// Gives the caller the sole right to talk to the payment provider about a pending booking.
    /// The lease expires by itself, so a crashed instance does not block the booking.
    /// </summary>
    public async Task<Booking?> TryLeaseAsync(string bookingId, Guid token)
    {
        await using var command = dataSource.CreateCommand(
            $"""
            UPDATE bookings SET lease_token = @token, lease_until = now() + interval '60 seconds'
            WHERE id = @id AND state = 'pending' AND (lease_until IS NULL OR lease_until < now())
            RETURNING {BookingColumns}
            """);
        command.Parameters.AddWithValue("id", bookingId);
        command.Parameters.AddWithValue("token", token);
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync() ? Read(reader) : null;
    }

    public async Task ReleaseLeaseAsync(string bookingId, Guid token)
    {
        await using var command = dataSource.CreateCommand(
            """
            UPDATE bookings
            SET lease_token = NULL, lease_until = NULL, next_retry_at = now() + interval '30 seconds'
            WHERE id = @id AND lease_token = @token
            """);
        command.Parameters.AddWithValue("id", bookingId);
        command.Parameters.AddWithValue("token", token);
        await command.ExecuteNonQueryAsync();
    }

    public async Task ConfirmAsync(string bookingId, string chargeId)
    {
        await using var command = dataSource.CreateCommand(
            "UPDATE bookings SET state = 'confirmed', charge_id = @charge WHERE id = @id AND state = 'pending'");
        command.Parameters.AddWithValue("id", bookingId);
        command.Parameters.AddWithValue("charge", chargeId);
        await command.ExecuteNonQueryAsync();
    }

    public async Task DeclineAsync(string bookingId)
    {
        await using var command = dataSource.CreateCommand(
            "UPDATE bookings SET state = 'declined' WHERE id = @id AND state = 'pending'");
        command.Parameters.AddWithValue("id", bookingId);
        await command.ExecuteNonQueryAsync();
    }

    public async Task NextPaymentAttemptAsync(string bookingId, int failedAttempt)
    {
        await using var command = dataSource.CreateCommand(
            """
            UPDATE bookings SET payment_attempt = payment_attempt + 1
            WHERE id = @id AND state = 'pending' AND payment_attempt = @attempt
            """);
        command.Parameters.AddWithValue("id", bookingId);
        command.Parameters.AddWithValue("attempt", failedAttempt);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>Pending bookings that nobody is working on and that are due for another try.</summary>
    public async Task<List<string>> FindStalledAsync(CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand(
            """
            SELECT id FROM bookings
            WHERE state = 'pending' AND next_retry_at < now() AND (lease_until IS NULL OR lease_until < now())
            ORDER BY next_retry_at LIMIT 20
            """);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var ids = new List<string>();
        while (await reader.ReadAsync(cancellationToken))
        {
            ids.Add(reader.GetString(0));
        }
        return ids;
    }

    private static async Task<Booking?> FindByKeyAsync(NpgsqlConnection connection, string idempotencyKey)
    {
        await using var command = new NpgsqlCommand(
            $"SELECT {BookingColumns} FROM bookings WHERE idempotency_key = @key", connection);
        command.Parameters.AddWithValue("key", idempotencyKey);
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync() ? Read(reader) : null;
    }

    private static Booking Read(NpgsqlDataReader reader) => new(
        reader.GetString(0), reader.GetString(1), reader.GetString(2),
        reader.GetInt64(3), reader.GetString(4), reader.GetInt32(5));
}
