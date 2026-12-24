using Npgsql;

namespace BookingService;

public static class BookingStatus
{
    public const string Pending = "pending";     // holds a seat, payment outcome not yet known
    public const string Confirmed = "confirmed"; // paid
    public const string Declined = "declined";   // payment declined, seat released
    public const string SoldOut = "sold_out";    // never held a seat
}

public sealed record Booking(
    Guid Id,
    Guid EventId,
    string CustomerId,
    long AmountCents,
    string Status,
    int Attempt,
    bool ChargeStarted,
    Guid? LockToken);

public sealed record EventView(Guid EventId, string Name, int Capacity, long PriceCents, long SeatsBooked);

/// <summary>
/// All coordination between the service instances goes through this class and the database.
/// Every timestamp is taken from the database clock, so clock skew between instances does not matter.
/// </summary>
public sealed class BookingStore(NpgsqlDataSource db)
{
    private const string Columns =
        "id, event_id, customer_id, amount_cents, status, attempt, charge_started, lock_token";

    public async Task InitializeAsync()
    {
        await using var connection = await db.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();

        // Both instances may start at once; the lock makes them create the schema one after the other.
        await using var command = new NpgsqlCommand(
            """
            SELECT pg_advisory_xact_lock(727274001);

            CREATE TABLE IF NOT EXISTS events (
                id          uuid PRIMARY KEY,
                name        text NOT NULL,
                capacity    integer NOT NULL CHECK (capacity >= 0),
                price_cents bigint NOT NULL CHECK (price_cents > 0)
            );

            CREATE TABLE IF NOT EXISTS bookings (
                id              uuid PRIMARY KEY,
                idempotency_key text NOT NULL UNIQUE,
                event_id        uuid NOT NULL REFERENCES events (id),
                customer_id     text NOT NULL,
                amount_cents    bigint NOT NULL,
                status          text NOT NULL
                    CHECK (status IN ('pending', 'confirmed', 'declined', 'sold_out')),
                attempt         integer NOT NULL DEFAULT 1,
                charge_started  boolean NOT NULL DEFAULT false,
                charge_id       text,
                lock_token      uuid,
                locked_until    timestamptz,
                tries           integer NOT NULL DEFAULT 0,
                next_retry_at   timestamptz NOT NULL
            );

            CREATE INDEX IF NOT EXISTS bookings_event_status ON bookings (event_id, status);
            CREATE INDEX IF NOT EXISTS bookings_pending ON bookings (next_retry_at) WHERE status = 'pending';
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
            ? new EventView(id, reader.GetString(0), reader.GetInt32(1), reader.GetInt64(2), reader.GetInt64(3))
            : null;
    }

    /// <summary>
    /// Records the first request for an idempotency key, holding a seat if one is free.
    /// Returns the booking stored under the key (possibly from an earlier request),
    /// or null if the key is new and the event does not exist.
    /// </summary>
    public async Task<Booking?> ReserveAsync(string key, Guid eventId, string customerId)
    {
        if (await FindByKeyAsync(key) is { } existing) return existing;

        await using (var connection = await db.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            int capacity;
            long price;

            // The row lock serialises seat allocation per event across all instances.
            await using (var lockEvent = new NpgsqlCommand(
                "SELECT capacity, price_cents FROM events WHERE id = @event FOR NO KEY UPDATE",
                connection, transaction))
            {
                lockEvent.Parameters.AddWithValue("event", eventId);
                await using var reader = await lockEvent.ExecuteReaderAsync();
                if (!await reader.ReadAsync()) return null;
                capacity = reader.GetInt32(0);
                price = reader.GetInt64(1);
            }

            await using var insert = new NpgsqlCommand(
                """
                INSERT INTO bookings (id, idempotency_key, event_id, customer_id, amount_cents, status, next_retry_at)
                SELECT @id, @key, @event, @customer, @amount,
                       CASE WHEN (SELECT count(*) FROM bookings
                                  WHERE event_id = @event AND status IN ('pending', 'confirmed')) < @capacity
                            THEN 'pending' ELSE 'sold_out' END,
                       now() + interval '30 seconds'
                ON CONFLICT (idempotency_key) DO NOTHING
                """,
                connection, transaction);
            insert.Parameters.AddWithValue("id", Guid.NewGuid());
            insert.Parameters.AddWithValue("key", key);
            insert.Parameters.AddWithValue("event", eventId);
            insert.Parameters.AddWithValue("customer", customerId);
            insert.Parameters.AddWithValue("amount", price);
            insert.Parameters.AddWithValue("capacity", capacity);
            await insert.ExecuteNonQueryAsync();
            await transaction.CommitAsync();
        }

        return await FindByKeyAsync(key)
            ?? throw new InvalidOperationException("Booking missing after insert.");
    }

    private async Task<Booking?> FindByKeyAsync(string key)
    {
        await using var command = db.CreateCommand($"SELECT {Columns} FROM bookings WHERE idempotency_key = @key");
        command.Parameters.AddWithValue("key", key);
        return await ReadBookingAsync(command);
    }

    public async Task<Booking> GetBookingAsync(Guid id)
    {
        await using var command = db.CreateCommand($"SELECT {Columns} FROM bookings WHERE id = @id");
        command.Parameters.AddWithValue("id", id);
        return await ReadBookingAsync(command)
            ?? throw new InvalidOperationException($"Booking {id} not found.");
    }

    /// <summary>Takes the right to process a pending booking. Null if someone else has it.</summary>
    public async Task<Booking?> TryClaimAsync(Guid id)
    {
        await using var command = db.CreateCommand(
            $"""
            UPDATE bookings
            SET lock_token = @token,
                locked_until = now() + interval '60 seconds',
                tries = tries + 1,
                next_retry_at = now() + make_interval(secs => LEAST(600, 30 * (tries + 1)))
            WHERE id = @id AND status = 'pending' AND (locked_until IS NULL OR locked_until < now())
            RETURNING {Columns}
            """);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("token", Guid.NewGuid());
        return await ReadBookingAsync(command);
    }

    public Task ReleaseAsync(Booking booking) => ExecuteFencedAsync(
        "UPDATE bookings SET lock_token = NULL, locked_until = NULL WHERE id = @id AND lock_token = @token",
        booking);

    /// <summary>Must succeed before a charge is sent. False if the claim has been lost.</summary>
    public async Task<bool> MarkChargeStartedAsync(Booking booking) => await ExecuteFencedAsync(
        "UPDATE bookings SET charge_started = true WHERE id = @id AND lock_token = @token AND status = 'pending'",
        booking) == 1;

    /// <summary>Moves on to a new provider key. Only safe once the current key is known to have charged nothing.</summary>
    public Task NextAttemptAsync(Booking booking) => ExecuteFencedAsync(
        "UPDATE bookings SET attempt = attempt + 1 WHERE id = @id AND lock_token = @token AND status = 'pending'",
        booking);

    public Task DeclineAsync(Booking booking) => ExecuteFencedAsync(
        "UPDATE bookings SET status = 'declined' WHERE id = @id AND lock_token = @token AND status = 'pending'",
        booking);

    // Not fenced by the lock token: a successful charge is a fact, whoever observed it.
    public async Task ConfirmAsync(Guid id, string chargeId)
    {
        await using var command = db.CreateCommand(
            "UPDATE bookings SET status = 'confirmed', charge_id = @charge WHERE id = @id AND status = 'pending'");
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("charge", chargeId);
        await command.ExecuteNonQueryAsync();
    }

    public async Task<List<Guid>> FindDueAsync(int limit)
    {
        await using var command = db.CreateCommand(
            """
            SELECT id FROM bookings
            WHERE status = 'pending' AND next_retry_at <= now()
              AND (locked_until IS NULL OR locked_until < now())
            ORDER BY next_retry_at
            LIMIT @limit
            """);
        command.Parameters.AddWithValue("limit", limit);
        await using var reader = await command.ExecuteReaderAsync();
        var ids = new List<Guid>();
        while (await reader.ReadAsync()) ids.Add(reader.GetGuid(0));
        return ids;
    }

    private async Task<int> ExecuteFencedAsync(string sql, Booking booking)
    {
        await using var command = db.CreateCommand(sql);
        command.Parameters.AddWithValue("id", booking.Id);
        command.Parameters.AddWithValue("token", booking.LockToken!.Value);
        return await command.ExecuteNonQueryAsync();
    }

    private static async Task<Booking?> ReadBookingAsync(NpgsqlCommand command)
    {
        await using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync()) return null;
        return new Booking(
            reader.GetGuid(0),
            reader.GetGuid(1),
            reader.GetString(2),
            reader.GetInt64(3),
            reader.GetString(4),
            reader.GetInt32(5),
            reader.GetBoolean(6),
            reader.IsDBNull(7) ? null : reader.GetGuid(7));
    }
}
