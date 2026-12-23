using System.Data;
using Npgsql;

namespace BookingService;

public static class BookingState
{
    /// <summary>Holds a seat; the outcome of the payment is not yet recorded.</summary>
    public const string Pending = "pending";

    // Final states. These are the stored result of an idempotency key and never change.
    public const string Confirmed = "confirmed";
    public const string Declined = "declined";
    public const string SoldOut = "sold_out";
    public const string EventNotFound = "event_not_found";
}

public sealed record Booking(
    string IdempotencyKey,
    Guid BookingId,
    Guid? EventId,
    string CustomerId,
    int AmountCents,
    string State);

public sealed record EventDetails(Guid EventId, string Name, int Capacity, int PriceCents, long SeatsBooked);

public sealed class BookingStore(NpgsqlDataSource db)
{
    private const string Columns = "idempotency_key, booking_id, event_id, customer_id, amount_cents, state";

    public async Task InitializeAsync()
    {
        await using var connection = await db.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted);

        // Both instances may start at the same time; CREATE ... IF NOT EXISTS alone can race.
        await using var command = new NpgsqlCommand(
            """
            SELECT pg_advisory_xact_lock(7240114);

            CREATE TABLE IF NOT EXISTS events (
                event_id    uuid    PRIMARY KEY,
                name        text    NOT NULL,
                capacity    integer NOT NULL CHECK (capacity >= 0),
                price_cents integer NOT NULL CHECK (price_cents > 0)
            );

            CREATE TABLE IF NOT EXISTS bookings (
                idempotency_key text        PRIMARY KEY,
                booking_id      uuid        NOT NULL UNIQUE,
                event_id        uuid        REFERENCES events (event_id),
                customer_id     text        NOT NULL,
                amount_cents    integer     NOT NULL,
                state           text        NOT NULL
                    CHECK (state IN ('pending', 'confirmed', 'declined', 'sold_out', 'event_not_found')),
                charge_id       text,
                lease_owner     uuid,
                lease_until     timestamptz,
                last_attempt_at timestamptz NOT NULL DEFAULT now()
            );

            CREATE INDEX IF NOT EXISTS bookings_event_state ON bookings (event_id, state);
            CREATE INDEX IF NOT EXISTS bookings_pending ON bookings (last_attempt_at) WHERE state = 'pending';
            """,
            connection,
            transaction);
        await command.ExecuteNonQueryAsync();
        await transaction.CommitAsync();
    }

    public async Task<Guid> CreateEventAsync(string name, int capacity, int priceCents)
    {
        var eventId = Guid.NewGuid();
        await using var command = db.CreateCommand(
            "INSERT INTO events (event_id, name, capacity, price_cents) VALUES (@id, @name, @capacity, @price)");
        command.Parameters.AddWithValue("id", eventId);
        command.Parameters.AddWithValue("name", name);
        command.Parameters.AddWithValue("capacity", capacity);
        command.Parameters.AddWithValue("price", priceCents);
        await command.ExecuteNonQueryAsync();
        return eventId;
    }

    public async Task<EventDetails?> GetEventAsync(Guid eventId)
    {
        await using var command = db.CreateCommand(
            """
            SELECT e.name, e.capacity, e.price_cents,
                   (SELECT count(*) FROM bookings b WHERE b.event_id = e.event_id AND b.state = 'confirmed')
            FROM events e
            WHERE e.event_id = @id
            """);
        command.Parameters.AddWithValue("id", eventId);
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync()
            ? new EventDetails(eventId, reader.GetString(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetInt64(3))
            : null;
    }

    public async Task<Booking?> FindAsync(string idempotencyKey)
    {
        await using var command = db.CreateCommand($"SELECT {Columns} FROM bookings WHERE idempotency_key = @key");
        command.Parameters.AddWithValue("key", idempotencyKey);
        return await ReadBookingAsync(command);
    }

    /// <summary>
    /// Records the first request for a key. If a seat is free it is held by a pending booking,
    /// leased to <paramref name="leaseOwner"/>. Returns null if the key already exists.
    /// </summary>
    public async Task<Booking?> TryCreateAsync(
        string idempotencyKey, Guid? eventId, string customerId, Guid leaseOwner, TimeSpan lease)
    {
        await using var connection = await db.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted);

        var state = BookingState.EventNotFound;
        var price = 0;
        Guid? knownEventId = null;

        if (eventId is { } id)
        {
            // The row lock serialises seat allocation per event, across both instances.
            var capacity = 0;
            await using (var lockEvent = new NpgsqlCommand(
                "SELECT capacity, price_cents FROM events WHERE event_id = @id FOR NO KEY UPDATE",
                connection,
                transaction))
            {
                lockEvent.Parameters.AddWithValue("id", id);
                await using var reader = await lockEvent.ExecuteReaderAsync();
                if (await reader.ReadAsync())
                {
                    knownEventId = id;
                    capacity = reader.GetInt32(0);
                    price = reader.GetInt32(1);
                }
            }

            if (knownEventId is not null)
            {
                // A separate statement, so that it sees everything committed before the lock was granted.
                await using var count = new NpgsqlCommand(
                    "SELECT count(*) FROM bookings WHERE event_id = @id AND state IN ('pending', 'confirmed')",
                    connection,
                    transaction);
                count.Parameters.AddWithValue("id", id);
                var taken = (long)(await count.ExecuteScalarAsync())!;
                state = taken < capacity ? BookingState.Pending : BookingState.SoldOut;
            }
        }

        var pending = state == BookingState.Pending;
        Booking? created;
        await using (var insert = new NpgsqlCommand(
            $"""
            INSERT INTO bookings
                (idempotency_key, booking_id, event_id, customer_id, amount_cents, state, lease_owner, lease_until)
            VALUES
                (@key, @bookingId, @eventId, @customerId, @amount, @state, @owner, now() + @lease::interval)
            ON CONFLICT (idempotency_key) DO NOTHING
            RETURNING {Columns}
            """,
            connection,
            transaction))
        {
            insert.Parameters.AddWithValue("key", idempotencyKey);
            insert.Parameters.AddWithValue("bookingId", Guid.NewGuid());
            insert.Parameters.AddWithValue("eventId", (object?)knownEventId ?? DBNull.Value);
            insert.Parameters.AddWithValue("customerId", customerId);
            insert.Parameters.AddWithValue("amount", price);
            insert.Parameters.AddWithValue("state", state);
            insert.Parameters.AddWithValue("owner", pending ? leaseOwner : DBNull.Value);
            insert.Parameters.AddWithValue("lease", pending ? lease : DBNull.Value);
            created = await ReadBookingAsync(insert);
        }

        await transaction.CommitAsync();
        return created;
    }

    /// <summary>Takes the right to process a pending booking, if nobody else currently has it.</summary>
    public async Task<bool> TryClaimAsync(Guid bookingId, Guid leaseOwner, TimeSpan lease)
    {
        await using var command = db.CreateCommand(
            """
            UPDATE bookings
            SET lease_owner = @owner, lease_until = now() + @lease, last_attempt_at = now()
            WHERE booking_id = @id AND state = 'pending' AND (lease_until IS NULL OR lease_until < now())
            """);
        command.Parameters.AddWithValue("id", bookingId);
        command.Parameters.AddWithValue("owner", leaseOwner);
        command.Parameters.AddWithValue("lease", lease);
        return await command.ExecuteNonQueryAsync() == 1;
    }

    public async Task ReleaseAsync(Guid bookingId, Guid leaseOwner)
    {
        await using var command = db.CreateCommand(
            "UPDATE bookings SET lease_owner = NULL, lease_until = NULL WHERE booking_id = @id AND lease_owner = @owner");
        command.Parameters.AddWithValue("id", bookingId);
        command.Parameters.AddWithValue("owner", leaseOwner);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>
    /// Confirms a booking for which the money has been taken. The seat is already held, so this
    /// does not depend on the lease.
    /// </summary>
    public async Task ConfirmAsync(Guid bookingId, string chargeId)
    {
        await using var command = db.CreateCommand(
            "UPDATE bookings SET state = 'confirmed', charge_id = @charge WHERE booking_id = @id AND state = 'pending'");
        command.Parameters.AddWithValue("id", bookingId);
        command.Parameters.AddWithValue("charge", chargeId);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>Records a declined payment, which frees the seat. Only the lease holder may do this.</summary>
    public async Task DeclineAsync(Guid bookingId, Guid leaseOwner)
    {
        await using var command = db.CreateCommand(
            "UPDATE bookings SET state = 'declined' WHERE booking_id = @id AND state = 'pending' AND lease_owner = @owner");
        command.Parameters.AddWithValue("id", bookingId);
        command.Parameters.AddWithValue("owner", leaseOwner);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>Pending bookings that nobody is working on and that have not been tried for a while.</summary>
    public async Task<IReadOnlyList<Booking>> FindAbandonedAsync(TimeSpan idleFor, int limit)
    {
        await using var command = db.CreateCommand(
            $"""
            SELECT {Columns} FROM bookings
            WHERE state = 'pending'
              AND (lease_until IS NULL OR lease_until < now())
              AND last_attempt_at < now() - @idle
            ORDER BY last_attempt_at
            LIMIT @limit
            """);
        command.Parameters.AddWithValue("idle", idleFor);
        command.Parameters.AddWithValue("limit", limit);

        var result = new List<Booking>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            result.Add(Map(reader));
        }

        return result;
    }

    private static async Task<Booking?> ReadBookingAsync(NpgsqlCommand command)
    {
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync() ? Map(reader) : null;
    }

    private static Booking Map(NpgsqlDataReader reader) => new(
        reader.GetString(0),
        reader.GetGuid(1),
        reader.IsDBNull(2) ? null : reader.GetGuid(2),
        reader.GetString(3),
        reader.GetInt32(4),
        reader.GetString(5));
}
