using Npgsql;

namespace BookingService;

/// <summary>
/// The outcome stored for one Idempotency-Key. Only <see cref="BookingState.Pending"/> can change;
/// every other state is final and is replayed to later requests with the same key.
/// </summary>
public static class BookingState
{
    public const string Pending = "pending";     // holds a seat, payment outcome not yet settled
    public const string Confirmed = "confirmed"; // paid, holds a seat
    public const string Declined = "declined";
    public const string SoldOut = "sold_out";
    public const string NotFound = "not_found";
    public const string Invalid = "invalid";
}

public sealed record Booking(
    Guid Id,
    string IdempotencyKey,
    Guid? EventId,
    string? CustomerId,
    long AmountCents,
    string State,
    int PaymentAttempt);

public sealed record Event(Guid Id, string Name, int Capacity, long PriceCents, long SeatsBooked);

public enum ReservationStatus
{
    /// <summary>A pending booking was created; the caller holds its lease.</summary>
    Created,
    /// <summary>A final or earlier row exists for the key.</summary>
    Existing,
    /// <summary>No seat is available right now, but some are held by unsettled payments.</summary>
    SeatsHeld,
    EventNotFound
}

public sealed record Reservation(ReservationStatus Status, Booking? Booking = null);

public sealed class BookingStore(NpgsqlDataSource db)
{
    /// <summary>How long one worker owns a pending booking. Must exceed the processing deadline.</summary>
    private const string LeaseDuration = "interval '60 seconds'";

    private const string Columns =
        "id, idempotency_key, event_id, customer_id, amount_cents, state, payment_attempt";

    public async Task InitializeAsync()
    {
        await using var connection = await db.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();

        // Both instances may start at once; the lock serialises schema creation.
        await using var command = Command(connection, transaction, """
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
                event_id        uuid REFERENCES events (id),
                customer_id     text,
                amount_cents    bigint NOT NULL DEFAULT 0,
                state           text NOT NULL,
                payment_attempt integer NOT NULL DEFAULT 1,
                lease_token     uuid,
                lease_until     timestamptz NOT NULL DEFAULT now()
            );

            CREATE INDEX IF NOT EXISTS bookings_event_state ON bookings (event_id, state);
            CREATE INDEX IF NOT EXISTS bookings_pending ON bookings (lease_until) WHERE state = 'pending';
            """);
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

    public async Task<Event?> FindEventAsync(Guid id)
    {
        await using var connection = await db.OpenConnectionAsync();
        await using var command = Command(connection, null, """
            SELECT name, capacity, price_cents,
                   (SELECT count(*) FROM bookings WHERE event_id = events.id AND state = 'confirmed')
            FROM events WHERE id = @id
            """, ("id", id));
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync()
            ? new Event(id, reader.GetString(0), reader.GetInt32(1), reader.GetInt64(2), reader.GetInt64(3))
            : null;
    }

    public async Task<Booking?> FindByKeyAsync(string key)
    {
        await using var connection = await db.OpenConnectionAsync();
        await using var command = Command(connection, null,
            $"SELECT {Columns} FROM bookings WHERE idempotency_key = @key", ("key", key));
        return await ReadBookingAsync(command);
    }

    /// <summary>Stores a final rejection for the key, or returns what is already stored for it.</summary>
    public async Task<Booking> RecordRejectionAsync(string key, string state)
    {
        await ExecuteAsync("""
            INSERT INTO bookings (id, idempotency_key, state) VALUES (@id, @key, @state)
            ON CONFLICT (idempotency_key) DO NOTHING
            """, ("id", Guid.NewGuid()), ("key", key), ("state", state));
        return (await FindByKeyAsync(key))!;
    }

    /// <summary>
    /// Takes a seat before any money moves. The lock on the event row serialises reservations
    /// for one event across all instances, so capacity cannot be exceeded.
    /// </summary>
    public async Task<Reservation> ReserveAsync(string key, Guid eventId, string customerId, Guid leaseToken)
    {
        await using (var connection = await db.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            int capacity;
            long price;
            await using (var command = Command(connection, transaction,
                "SELECT capacity, price_cents FROM events WHERE id = @id FOR UPDATE", ("id", eventId)))
            await using (var reader = await command.ExecuteReaderAsync())
            {
                if (!await reader.ReadAsync())
                    return new Reservation(ReservationStatus.EventNotFound);
                capacity = reader.GetInt32(0);
                price = reader.GetInt64(1);
            }

            long confirmed;
            long taken;
            await using (var command = Command(connection, transaction, """
                SELECT count(*) FILTER (WHERE state = 'confirmed'), count(*)
                FROM bookings WHERE event_id = @id AND state IN ('pending', 'confirmed')
                """, ("id", eventId)))
            await using (var reader = await command.ExecuteReaderAsync())
            {
                await reader.ReadAsync();
                confirmed = reader.GetInt64(0);
                taken = reader.GetInt64(1);
            }

            var soldOut = confirmed >= capacity;
            if (!soldOut && taken >= capacity)
            {
                // A duplicate of the request that holds the seat must not be told to wait for itself.
                await transaction.RollbackAsync();
                var own = await FindByKeyAsync(key);
                return own is null
                    ? new Reservation(ReservationStatus.SeatsHeld)
                    : new Reservation(ReservationStatus.Existing, own);
            }

            await using (var command = Command(connection, transaction, $"""
                INSERT INTO bookings
                    (id, idempotency_key, event_id, customer_id, amount_cents, state, lease_token, lease_until)
                VALUES
                    (@id, @key, @event, @customer, @amount, @state, @token, now() + {LeaseDuration})
                ON CONFLICT (idempotency_key) DO NOTHING
                RETURNING {Columns}
                """,
                ("id", Guid.NewGuid()), ("key", key), ("event", eventId), ("customer", customerId),
                ("amount", price), ("state", soldOut ? BookingState.SoldOut : BookingState.Pending),
                ("token", leaseToken)))
            {
                var inserted = await ReadBookingAsync(command);
                if (inserted is not null)
                {
                    await transaction.CommitAsync();
                    return new Reservation(
                        soldOut ? ReservationStatus.Existing : ReservationStatus.Created, inserted);
                }
            }
        }

        return new Reservation(ReservationStatus.Existing, await FindByKeyAsync(key));
    }

    /// <summary>Takes ownership of a pending booking, unless someone else is working on it.</summary>
    public async Task<Booking?> TryClaimAsync(Guid id, Guid leaseToken)
    {
        await using var connection = await db.OpenConnectionAsync();
        await using var command = Command(connection, null, $"""
            UPDATE bookings SET lease_token = @token, lease_until = now() + {LeaseDuration}
            WHERE id = @id AND state = 'pending' AND (lease_token IS NULL OR lease_until < now())
            RETURNING {Columns}
            """, ("id", id), ("token", leaseToken));
        return await ReadBookingAsync(command);
    }

    public Task ReleaseAsync(Guid id, Guid leaseToken) => ExecuteAsync(
        "UPDATE bookings SET lease_token = NULL, lease_until = now() WHERE id = @id AND lease_token = @token",
        ("id", id), ("token", leaseToken));

    /// <summary>Moves a pending booking to a final state. Has no effect on a settled booking.</summary>
    public Task SettleAsync(Guid id, string state) => ExecuteAsync(
        "UPDATE bookings SET state = @state WHERE id = @id AND state = 'pending'",
        ("id", id), ("state", state));

    /// <summary>Makes the next charge use a new provider idempotency key.</summary>
    public Task NextPaymentAttemptAsync(Guid id, Guid leaseToken) => ExecuteAsync("""
        UPDATE bookings SET payment_attempt = payment_attempt + 1
        WHERE id = @id AND state = 'pending' AND lease_token = @token
        """, ("id", id), ("token", leaseToken));

    /// <summary>Pending bookings that nobody has touched for a while.</summary>
    public async Task<List<Guid>> FindAbandonedAsync()
    {
        await using var connection = await db.OpenConnectionAsync();
        await using var command = Command(connection, null, """
            SELECT id FROM bookings
            WHERE state = 'pending' AND lease_until < now() - interval '30 seconds'
            ORDER BY lease_until LIMIT 20
            """);
        await using var reader = await command.ExecuteReaderAsync();
        var ids = new List<Guid>();
        while (await reader.ReadAsync())
            ids.Add(reader.GetGuid(0));
        return ids;
    }

    private async Task ExecuteAsync(string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = await db.OpenConnectionAsync();
        await using var command = Command(connection, null, sql, parameters);
        await command.ExecuteNonQueryAsync();
    }

    private static NpgsqlCommand Command(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        string sql,
        params (string Name, object Value)[] parameters)
    {
        var command = new NpgsqlCommand(sql, connection, transaction);
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value);
        return command;
    }

    private static async Task<Booking?> ReadBookingAsync(NpgsqlCommand command)
    {
        await using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync())
            return null;

        return new Booking(
            reader.GetGuid(0),
            reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetGuid(2),
            reader.IsDBNull(3) ? null : reader.GetString(3),
            reader.GetInt64(4),
            reader.GetString(5),
            reader.GetInt32(6));
    }
}
