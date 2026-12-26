using Npgsql;

namespace BookingService;

public static class BookingStatus
{
    /// <summary>Holds a seat; the outcome of the payment is not known yet.</summary>
    public const string Pending = "pending";

    /// <summary>Holds a seat and is paid. Final.</summary>
    public const string Confirmed = "confirmed";

    /// <summary>The provider declined. No seat. Final.</summary>
    public const string Declined = "declined";

    /// <summary>There was no free seat. Final.</summary>
    public const string SoldOut = "sold_out";

    /// <summary>The provider failed without charging. No seat. A repeated request starts a new attempt.</summary>
    public const string Failed = "failed";
}

public sealed record Event(Guid Id, string Name, int Capacity, long PriceCents, long SeatsBooked);

/// <param name="Attempt">Payment attempt; each attempt has its own idempotency key at the provider.</param>
/// <param name="AttemptIsOld">The attempt started so long ago that the provider cannot still be working on it.</param>
public sealed record Booking(
    Guid Id, Guid EventId, string CustomerId, long AmountCents, string Status, int Attempt, bool AttemptIsOld);

/// <summary>
/// All database access. Seats are counted in events.seats_held, which includes pending bookings, so a
/// seat is always reserved before the customer is charged. Transactions lock the booking row before the
/// event row, and none stays open during a call to the payment provider.
/// </summary>
public sealed class Store(NpgsqlDataSource db)
{
    // Must be longer than the slowest BookingProcessor run (two lookups and one charge).
    private const string Lease = "interval '35 seconds'";

    private const string BookingColumns =
        "id, event_id, customer_id, amount_cents, status, attempt, attempt_started_at < now() - interval '2 minutes'";

    public async Task CreateSchemaAsync()
    {
        await using var connection = await db.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();

        // Both instances can start at the same time; let one of them create the schema.
        await using (var mutex = new NpgsqlCommand("SELECT pg_advisory_xact_lock(7203114)", connection, transaction))
            await mutex.ExecuteNonQueryAsync();

        await using (var schema = new NpgsqlCommand(
            """
            CREATE TABLE IF NOT EXISTS events (
                id          uuid PRIMARY KEY,
                name        text NOT NULL,
                capacity    integer NOT NULL CHECK (capacity >= 0),
                price_cents bigint NOT NULL CHECK (price_cents >= 0),
                seats_held  integer NOT NULL DEFAULT 0,
                CHECK (seats_held BETWEEN 0 AND capacity)
            );

            CREATE TABLE IF NOT EXISTS bookings (
                id                 uuid PRIMARY KEY,
                idempotency_key    text NOT NULL UNIQUE,
                event_id           uuid NOT NULL REFERENCES events (id),
                customer_id        text NOT NULL,
                amount_cents       bigint NOT NULL,
                status             text NOT NULL
                    CHECK (status IN ('pending', 'confirmed', 'declined', 'sold_out', 'failed')),
                charge_id          text,
                attempt            integer NOT NULL DEFAULT 1,
                attempt_started_at timestamptz NOT NULL DEFAULT now(),
                claimed_at         timestamptz NOT NULL DEFAULT now(),
                lease_until        timestamptz NOT NULL,
                created_at         timestamptz NOT NULL DEFAULT now(),
                CHECK (status <> 'confirmed' OR charge_id IS NOT NULL)
            );

            CREATE INDEX IF NOT EXISTS bookings_confirmed ON bookings (event_id) WHERE status = 'confirmed';
            CREATE INDEX IF NOT EXISTS bookings_pending ON bookings (claimed_at) WHERE status = 'pending';
            """, connection, transaction))
            await schema.ExecuteNonQueryAsync();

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

    public async Task<Event?> GetEventAsync(Guid id)
    {
        await using var command = db.CreateCommand(
            """
            SELECT id, name, capacity, price_cents,
                   (SELECT count(*) FROM bookings WHERE event_id = events.id AND status = 'confirmed')
            FROM events WHERE id = @id
            """);
        command.Parameters.AddWithValue("id", id);
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync()
            ? new Event(reader.GetGuid(0), reader.GetString(1), reader.GetInt32(2), reader.GetInt64(3), reader.GetInt64(4))
            : null;
    }

    public async Task<Booking?> FindByKeyAsync(string idempotencyKey)
    {
        await using var command = db.CreateCommand(
            $"SELECT {BookingColumns} FROM bookings WHERE idempotency_key = @key");
        command.Parameters.AddWithValue("key", idempotencyKey);
        return await ReadBookingAsync(command);
    }

    /// <summary>
    /// Records the first request with this key and reserves a seat. The result is pending (claimed by the
    /// caller) or sold out. Returns null when another request with the same key was first.
    /// </summary>
    public async Task<Booking?> TryCreateAsync(Event forEvent, string idempotencyKey, string customerId)
    {
        await using var connection = await db.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();

        await using var insert = new NpgsqlCommand(
            $"""
            INSERT INTO bookings (id, idempotency_key, event_id, customer_id, amount_cents, status, lease_until)
            VALUES (@id, @key, @event, @customer, @amount, 'pending', now() + {Lease})
            ON CONFLICT (idempotency_key) DO NOTHING
            RETURNING {BookingColumns}
            """, connection, transaction);
        insert.Parameters.AddWithValue("id", Guid.NewGuid());
        insert.Parameters.AddWithValue("key", idempotencyKey);
        insert.Parameters.AddWithValue("event", forEvent.Id);
        insert.Parameters.AddWithValue("customer", customerId);
        insert.Parameters.AddWithValue("amount", forEvent.PriceCents);

        return await ReserveSeatAndCommitAsync(await ReadBookingAsync(insert), connection, transaction);
    }

    /// <summary>
    /// Starts a new payment attempt for a failed booking. The result is pending (claimed by the caller) or
    /// sold out. Returns null when the booking is no longer failed.
    /// </summary>
    public async Task<Booking?> TryRestartAsync(Guid bookingId)
    {
        await using var connection = await db.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();

        await using var restart = new NpgsqlCommand(
            $"""
            UPDATE bookings
            SET status = 'pending', attempt = attempt + 1, attempt_started_at = now(),
                claimed_at = now(), lease_until = now() + {Lease}
            WHERE id = @id AND status = 'failed'
            RETURNING {BookingColumns}
            """, connection, transaction);
        restart.Parameters.AddWithValue("id", bookingId);

        return await ReserveSeatAndCommitAsync(await ReadBookingAsync(restart), connection, transaction);
    }

    private static async Task<Booking?> ReserveSeatAndCommitAsync(
        Booking? booking, NpgsqlConnection connection, NpgsqlTransaction transaction)
    {
        if (booking is null)
            return null; // Disposing the transaction rolls it back.

        await using var reserve = new NpgsqlCommand(
            "UPDATE events SET seats_held = seats_held + 1 WHERE id = @event AND seats_held < capacity",
            connection, transaction);
        reserve.Parameters.AddWithValue("event", booking.EventId);

        if (await reserve.ExecuteNonQueryAsync() == 0)
        {
            await using var soldOut = new NpgsqlCommand(
                "UPDATE bookings SET status = 'sold_out' WHERE id = @id", connection, transaction);
            soldOut.Parameters.AddWithValue("id", booking.Id);
            await soldOut.ExecuteNonQueryAsync();
            booking = booking with { Status = BookingStatus.SoldOut };
        }

        await transaction.CommitAsync();
        return booking;
    }

    /// <summary>Claims a pending booking that nobody is working on; null when that is not possible.</summary>
    public async Task<Booking?> TryClaimAsync(Guid bookingId)
    {
        await using var command = db.CreateCommand(
            $"""
            UPDATE bookings SET claimed_at = now(), lease_until = now() + {Lease}
            WHERE id = @id AND status = 'pending' AND lease_until <= now()
            RETURNING {BookingColumns}
            """);
        command.Parameters.AddWithValue("id", bookingId);
        return await ReadBookingAsync(command);
    }

    /// <summary>Claims the pending booking that has been waiting longest, if there is one.</summary>
    public async Task<Booking?> TryClaimNextAsync()
    {
        await using var command = db.CreateCommand(
            $"""
            UPDATE bookings SET claimed_at = now(), lease_until = now() + {Lease}
            WHERE id = (
                SELECT id FROM bookings
                WHERE status = 'pending' AND lease_until <= now() AND claimed_at < now() - interval '10 seconds'
                ORDER BY claimed_at
                LIMIT 1
                FOR UPDATE SKIP LOCKED)
            RETURNING {BookingColumns}
            """);
        return await ReadBookingAsync(command);
    }

    /// <summary>Leaves the booking pending, so that a repeated request or the worker can continue with it.</summary>
    public async Task ReleaseClaimAsync(Booking booking)
    {
        await using var command = db.CreateCommand(
            "UPDATE bookings SET lease_until = now() WHERE id = @id AND status = 'pending' AND attempt = @attempt");
        command.Parameters.AddWithValue("id", booking.Id);
        command.Parameters.AddWithValue("attempt", booking.Attempt);
        await command.ExecuteNonQueryAsync();
    }

    public async Task ConfirmAsync(Booking booking, string chargeId)
    {
        await using var command = db.CreateCommand(
            """
            UPDATE bookings SET status = 'confirmed', charge_id = @charge
            WHERE id = @id AND status = 'pending' AND attempt = @attempt
            """);
        command.Parameters.AddWithValue("id", booking.Id);
        command.Parameters.AddWithValue("attempt", booking.Attempt);
        command.Parameters.AddWithValue("charge", chargeId);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>Ends the attempt without a booking (declined or failed) and frees the seat, atomically.</summary>
    public async Task CloseAsync(Booking booking, string status)
    {
        await using var command = db.CreateCommand(
            """
            WITH closed AS (
                UPDATE bookings SET status = @status
                WHERE id = @id AND status = 'pending' AND attempt = @attempt
                RETURNING event_id)
            UPDATE events SET seats_held = seats_held - 1 FROM closed WHERE events.id = closed.event_id
            """);
        command.Parameters.AddWithValue("id", booking.Id);
        command.Parameters.AddWithValue("attempt", booking.Attempt);
        command.Parameters.AddWithValue("status", status);
        await command.ExecuteNonQueryAsync();
    }

    public async Task<Booking> GetBookingAsync(Guid id)
    {
        await using var command = db.CreateCommand($"SELECT {BookingColumns} FROM bookings WHERE id = @id");
        command.Parameters.AddWithValue("id", id);
        return await ReadBookingAsync(command)
            ?? throw new InvalidOperationException($"Booking {id} does not exist.");
    }

    private static async Task<Booking?> ReadBookingAsync(NpgsqlCommand command)
    {
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync()
            ? new Booking(
                reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetInt64(3),
                reader.GetString(4), reader.GetInt32(5), reader.GetBoolean(6))
            : null;
    }
}
