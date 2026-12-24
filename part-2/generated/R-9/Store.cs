using Npgsql;

namespace BookingService;

public static class BookingState
{
    public const string Pending = "pending"; // holds a seat, payment outcome not yet known
    public const string Confirmed = "confirmed";
    public const string Declined = "declined";
    public const string SoldOut = "sold_out";
    public const string NotFound = "not_found";
    public const string Invalid = "invalid";
}

/// <summary>The first booking request made with an idempotency key, and how far it got.</summary>
public record BookingRequest(
    byte[] KeyHash,
    Guid BookingId,
    Guid? EventId,
    string? CustomerId,
    long? AmountCents,
    string State,
    int ChargeGeneration,
    bool ChargeAttempted);

public record Event(Guid Id, string Name, int Capacity, long PriceCents, long SeatsBooked);

public class Store(NpgsqlDataSource db)
{
    private const string Columns =
        "key_hash, booking_id, event_id, customer_id, amount_cents, state, charge_generation, charge_attempted";

    // Longer than BookingProcessor's deadline, so a lease only expires if its owner died.
    private const string LeaseExpiry = "now() + interval '60 seconds'";

    public async Task CreateSchemaAsync()
    {
        await using var connection = await db.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        // The advisory lock stops two instances that start together from creating the tables at once.
        await using var command = new NpgsqlCommand("""
            SELECT pg_advisory_xact_lock(727274);

            CREATE TABLE IF NOT EXISTS events (
                id          uuid PRIMARY KEY,
                name        text NOT NULL,
                capacity    integer NOT NULL CHECK (capacity >= 0),
                price_cents bigint NOT NULL CHECK (price_cents > 0)
            );

            CREATE TABLE IF NOT EXISTS booking_requests (
                key_hash          bytea PRIMARY KEY,
                idempotency_key   text NOT NULL,
                booking_id        uuid NOT NULL UNIQUE,
                event_id          uuid REFERENCES events (id),
                customer_id       text,
                amount_cents      bigint,
                state             text NOT NULL CHECK (state IN
                                      ('pending', 'confirmed', 'declined', 'sold_out', 'not_found', 'invalid')),
                charge_id         text,
                charge_generation integer NOT NULL DEFAULT 0,
                charge_attempted  boolean NOT NULL DEFAULT false,
                lease_token       uuid,
                lease_until       timestamptz,
                failures          integer NOT NULL DEFAULT 0,
                next_attempt_at   timestamptz NOT NULL DEFAULT now(),
                created_at        timestamptz NOT NULL DEFAULT now()
            );

            CREATE INDEX IF NOT EXISTS booking_requests_seats ON booking_requests (event_id, state);
            CREATE INDEX IF NOT EXISTS booking_requests_pending
                ON booking_requests (next_attempt_at) WHERE state = 'pending';
            """, connection, transaction);
        await command.ExecuteNonQueryAsync();
        await transaction.CommitAsync();
    }

    public async Task<Guid> CreateEventAsync(string name, int capacity, long priceCents)
    {
        var id = Guid.NewGuid();
        await ExecuteAsync(
            "INSERT INTO events (id, name, capacity, price_cents) VALUES (@id, @name, @capacity, @price)",
            ("id", id), ("name", name), ("capacity", capacity), ("price", priceCents));
        return id;
    }

    public async Task<Event?> GetEventAsync(Guid id)
    {
        await using var command = db.CreateCommand("""
            SELECT name, capacity, price_cents,
                   (SELECT count(*) FROM booking_requests WHERE event_id = events.id AND state = 'confirmed')
            FROM events WHERE id = @id
            """);
        command.Parameters.AddWithValue("id", id);
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync()
            ? new Event(id, reader.GetString(0), reader.GetInt32(1), reader.GetInt64(2), reader.GetInt64(3))
            : null;
    }

    public async Task<BookingRequest?> FindAsync(byte[] keyHash)
    {
        await using var command = db.CreateCommand($"SELECT {Columns} FROM booking_requests WHERE key_hash = @hash");
        command.Parameters.AddWithValue("hash", keyHash);
        return await ReadBookingAsync(command);
    }

    /// <summary>
    /// Saves the first request for a key. A pending result holds a seat and is leased to the caller (Owned).
    /// Returns no booking, and saves nothing, when the last seats are held by pending bookings.
    /// </summary>
    public async Task<(BookingRequest? Booking, bool Owned)> ReserveAsync(
        byte[] keyHash, string key, Guid? eventId, string? customerId, Guid leaseToken)
    {
        await using var connection = await db.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();

        NpgsqlCommand Command(string sql, params (string Name, object? Value)[] parameters)
        {
            var command = new NpgsqlCommand(sql, connection, transaction);
            foreach (var (name, value) in parameters)
            {
                command.Parameters.AddWithValue(name, value ?? DBNull.Value);
            }

            return command;
        }

        // Locking the event row serialises all reservations for one event, across both instances.
        int? capacity = null;
        long? price = null;
        if (customerId is not null && eventId is not null)
        {
            await using var lockEvent = Command(
                "SELECT capacity, price_cents FROM events WHERE id = @id FOR NO KEY UPDATE", ("id", eventId));
            await using var reader = await lockEvent.ExecuteReaderAsync();
            if (await reader.ReadAsync())
            {
                (capacity, price) = (reader.GetInt32(0), reader.GetInt64(1));
            }
        }

        var selectByKey = $"SELECT {Columns} FROM booking_requests WHERE key_hash = @hash";
        await using (var find = Command(selectByKey, ("hash", keyHash)))
        {
            if (await ReadBookingAsync(find) is { } existing)
            {
                return (existing, false);
            }
        }

        string state;
        if (customerId is null)
        {
            state = BookingState.Invalid;
        }
        else if (capacity is null)
        {
            state = BookingState.NotFound;
        }
        else
        {
            await using var count = Command("""
                SELECT count(*) FILTER (WHERE state = 'confirmed'), count(*) FILTER (WHERE state = 'pending')
                FROM booking_requests WHERE event_id = @id
                """, ("id", eventId));
            await using var reader = await count.ExecuteReaderAsync();
            await reader.ReadAsync();
            var (confirmed, pending) = (reader.GetInt64(0), reader.GetInt64(1));

            if (confirmed >= capacity)
            {
                state = BookingState.SoldOut;
            }
            else if (confirmed + pending >= capacity)
            {
                return (null, false);
            }
            else
            {
                state = BookingState.Pending;
            }
        }

        var isPending = state == BookingState.Pending;
        BookingRequest? inserted;
        await using (var insert = Command($"""
            INSERT INTO booking_requests
                (key_hash, idempotency_key, booking_id, event_id, customer_id, amount_cents, state,
                 lease_token, lease_until)
            VALUES (@hash, @key, @booking, @event, @customer, @amount, @state,
                    @token, CASE WHEN @state = 'pending' THEN {LeaseExpiry} END)
            ON CONFLICT (key_hash) DO NOTHING
            RETURNING {Columns}
            """,
            ("hash", keyHash), ("key", key), ("booking", Guid.NewGuid()),
            ("event", capacity is null ? null : eventId), ("customer", customerId),
            ("amount", price), ("state", state), ("token", isPending ? leaseToken : null)))
        {
            inserted = await ReadBookingAsync(insert);
        }

        if (inserted is null)
        {
            // The same key was saved concurrently through another event's URL.
            await using var find = Command(selectByKey, ("hash", keyHash));
            return (await ReadBookingAsync(find), false);
        }

        await transaction.CommitAsync();
        return (inserted, isPending);
    }

    public async Task<BookingRequest?> TryClaimAsync(byte[] keyHash, Guid leaseToken)
    {
        await using var command = db.CreateCommand($"""
            UPDATE booking_requests SET lease_token = @token, lease_until = {LeaseExpiry}
            WHERE key_hash = @hash AND state = 'pending' AND (lease_until IS NULL OR lease_until < now())
            RETURNING {Columns}
            """);
        command.Parameters.AddWithValue("token", leaseToken);
        command.Parameters.AddWithValue("hash", keyHash);
        return await ReadBookingAsync(command);
    }

    /// <summary>Claims a pending booking that nobody is working on and that is due for another attempt.</summary>
    public async Task<BookingRequest?> ClaimDueAsync(Guid leaseToken)
    {
        await using var command = db.CreateCommand($"""
            UPDATE booking_requests SET lease_token = @token, lease_until = {LeaseExpiry}
            WHERE key_hash = (
                SELECT key_hash FROM booking_requests
                WHERE state = 'pending' AND next_attempt_at <= now()
                  AND (lease_until IS NULL OR lease_until < now())
                ORDER BY next_attempt_at
                LIMIT 1
                FOR UPDATE SKIP LOCKED)
            RETURNING {Columns}
            """);
        command.Parameters.AddWithValue("token", leaseToken);
        return await ReadBookingAsync(command);
    }

    /// <summary>Records that money may be taken from now on. False if the lease was lost.</summary>
    public async Task<bool> MarkChargeAttemptedAsync(byte[] keyHash, Guid leaseToken) =>
        await ExecuteAsync("""
            UPDATE booking_requests SET charge_attempted = true
            WHERE key_hash = @hash AND lease_token = @token AND state = 'pending'
            """, ("hash", keyHash), ("token", leaseToken)) == 1;

    // Not tied to the lease: once the money is taken, the booking is confirmed whoever finds out.
    public Task ConfirmAsync(byte[] keyHash, string chargeId) =>
        ExecuteAsync(
            "UPDATE booking_requests SET state = 'confirmed', charge_id = @charge WHERE key_hash = @hash AND state = 'pending'",
            ("hash", keyHash), ("charge", chargeId));

    public Task DeclineAsync(byte[] keyHash, Guid leaseToken) =>
        ExecuteAsync("""
            UPDATE booking_requests SET state = 'declined'
            WHERE key_hash = @hash AND lease_token = @token AND state = 'pending'
            """, ("hash", keyHash), ("token", leaseToken));

    public Task NextChargeGenerationAsync(byte[] keyHash, Guid leaseToken) =>
        ExecuteAsync("""
            UPDATE booking_requests SET charge_generation = charge_generation + 1
            WHERE key_hash = @hash AND lease_token = @token AND state = 'pending'
            """, ("hash", keyHash), ("token", leaseToken));

    /// <summary>Gives up the lease on a still pending booking and schedules a retry with backoff.</summary>
    public Task ReleaseAsync(byte[] keyHash, Guid leaseToken) =>
        ExecuteAsync("""
            UPDATE booking_requests
            SET lease_token = NULL, lease_until = NULL, failures = failures + 1,
                next_attempt_at = now() + make_interval(secs => least(300, 5 * power(2, least(failures, 6))))
            WHERE key_hash = @hash AND lease_token = @token AND state = 'pending'
            """, ("hash", keyHash), ("token", leaseToken));

    private async Task<int> ExecuteAsync(string sql, params (string Name, object Value)[] parameters)
    {
        await using var command = db.CreateCommand(sql);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        return await command.ExecuteNonQueryAsync();
    }

    private static async Task<BookingRequest?> ReadBookingAsync(NpgsqlCommand command)
    {
        await using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync())
        {
            return null;
        }

        return new BookingRequest(
            reader.GetFieldValue<byte[]>(0),
            reader.GetGuid(1),
            reader.IsDBNull(2) ? null : reader.GetGuid(2),
            reader.IsDBNull(3) ? null : reader.GetString(3),
            reader.IsDBNull(4) ? null : reader.GetInt64(4),
            reader.GetString(5),
            reader.GetInt32(6),
            reader.GetBoolean(7));
    }
}
