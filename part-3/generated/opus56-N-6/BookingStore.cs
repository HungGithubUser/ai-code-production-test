using Npgsql;

namespace BookingService;

public static class BookingStatus
{
    /// <summary>Holds a seat; the outcome of the payment is not known yet.</summary>
    public const string Pending = "pending";
    public const string Confirmed = "confirmed";
    public const string Declined = "declined";
    public const string SoldOut = "sold_out";
}

public record EventDetails(Guid EventId, string Name, int Capacity, long PriceCents, int SeatsBooked);

/// <summary>The recorded outcome of one idempotency key.</summary>
public record Booking(Guid Id, Guid EventId, string CustomerId, long AmountCents, string Status);

public class BookingStore(NpgsqlDataSource db)
{
    private const string BookingColumns = "id, event_id, customer_id, amount_cents, status";

    public async Task CreateSchemaAsync()
    {
        await using var connection = await db.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();

        // CREATE ... IF NOT EXISTS is not safe when two instances start at the same time.
        await using (var takeLock = new NpgsqlCommand("SELECT pg_advisory_xact_lock(727401)", connection, transaction))
            await takeLock.ExecuteNonQueryAsync();

        await using (var create = new NpgsqlCommand(
            """
            CREATE TABLE IF NOT EXISTS events (
                id          uuid PRIMARY KEY,
                name        text NOT NULL,
                capacity    integer NOT NULL CHECK (capacity >= 0),
                price_cents bigint NOT NULL CHECK (price_cents >= 0)
            );

            CREATE TABLE IF NOT EXISTS bookings (
                id              uuid PRIMARY KEY,
                event_id        uuid NOT NULL REFERENCES events (id),
                customer_id     text NOT NULL,
                idempotency_key text NOT NULL UNIQUE,
                amount_cents    bigint NOT NULL,
                status          text NOT NULL CHECK (status IN ('pending', 'confirmed', 'declined', 'sold_out')),
                charge_id       text,
                lease_token     uuid,
                lease_until     timestamptz NOT NULL DEFAULT now(),
                updated_at      timestamptz NOT NULL DEFAULT now(),
                CHECK (status <> 'confirmed' OR charge_id IS NOT NULL)
            );

            CREATE INDEX IF NOT EXISTS bookings_event_status ON bookings (event_id, status);
            CREATE INDEX IF NOT EXISTS bookings_pending ON bookings (updated_at) WHERE status = 'pending';
            """, connection, transaction))
            await create.ExecuteNonQueryAsync();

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

    public async Task<EventDetails?> GetEventAsync(Guid id)
    {
        await using var command = db.CreateCommand(
            """
            SELECT e.id, e.name, e.capacity, e.price_cents,
                   (SELECT count(*)::int FROM bookings b WHERE b.event_id = e.id AND b.status = 'confirmed')
            FROM events e
            WHERE e.id = @id
            """);
        command.Parameters.AddWithValue("id", id);
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync()
            ? new EventDetails(reader.GetGuid(0), reader.GetString(1), reader.GetInt32(2), reader.GetInt64(3), reader.GetInt32(4))
            : null;
    }

    /// <summary>
    /// Returns the booking recorded for the key. If the key is new, records a pending booking that
    /// holds a seat, or a sold-out result when no seat is free. Returns null for an unknown event.
    /// </summary>
    public async Task<Booking?> ReserveAsync(Guid eventId, string customerId, string idempotencyKey)
    {
        if (await FindByKeyAsync(idempotencyKey) is { } existing)
            return existing;

        await using (var connection = await db.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            // The row lock serializes reservations for one event across all instances.
            int capacity;
            long priceCents;
            await using (var lockEvent = new NpgsqlCommand(
                "SELECT capacity, price_cents FROM events WHERE id = @id FOR UPDATE", connection, transaction))
            {
                lockEvent.Parameters.AddWithValue("id", eventId);
                await using var reader = await lockEvent.ExecuteReaderAsync();
                if (!await reader.ReadAsync())
                    return null;
                capacity = reader.GetInt32(0);
                priceCents = reader.GetInt64(1);
            }

            // This must be a separate statement: its snapshot is taken after the lock was acquired,
            // so it sees every reservation made by earlier holders of the lock.
            long seatsTaken;
            await using (var count = new NpgsqlCommand(
                "SELECT count(*) FROM bookings WHERE event_id = @id AND status IN ('pending', 'confirmed')",
                connection, transaction))
            {
                count.Parameters.AddWithValue("id", eventId);
                seatsTaken = (long)(await count.ExecuteScalarAsync())!;
            }

            var booking = new Booking(Guid.NewGuid(), eventId, customerId, priceCents,
                seatsTaken < capacity ? BookingStatus.Pending : BookingStatus.SoldOut);

            await using var insert = new NpgsqlCommand(
                """
                INSERT INTO bookings (id, event_id, customer_id, idempotency_key, amount_cents, status)
                VALUES (@id, @event, @customer, @key, @amount, @status)
                ON CONFLICT (idempotency_key) DO NOTHING
                """, connection, transaction);
            insert.Parameters.AddWithValue("id", booking.Id);
            insert.Parameters.AddWithValue("event", eventId);
            insert.Parameters.AddWithValue("customer", customerId);
            insert.Parameters.AddWithValue("key", idempotencyKey);
            insert.Parameters.AddWithValue("amount", priceCents);
            insert.Parameters.AddWithValue("status", booking.Status);
            if (await insert.ExecuteNonQueryAsync() == 1)
            {
                await transaction.CommitAsync();
                return booking;
            }
        }

        // A concurrent request with the same key committed first; its result counts.
        return await FindByKeyAsync(idempotencyKey)
            ?? throw new InvalidOperationException("The booking for a used idempotency key was not found.");
    }

    public async Task<Booking> GetBookingAsync(Guid id)
    {
        await using var command = db.CreateCommand($"SELECT {BookingColumns} FROM bookings WHERE id = @id");
        command.Parameters.AddWithValue("id", id);
        return (await ReadBookingsAsync(command)).Single();
    }

    /// <summary>Pending bookings that nobody is working on and nobody touched recently.</summary>
    public async Task<List<Booking>> GetStalePendingAsync(TimeSpan untouchedFor, int limit)
    {
        await using var command = db.CreateCommand(
            $"""
            SELECT {BookingColumns} FROM bookings
            WHERE status = 'pending' AND lease_until <= now() AND updated_at <= now() - @untouched
            ORDER BY updated_at
            LIMIT @limit
            """);
        command.Parameters.AddWithValue("untouched", untouchedFor);
        command.Parameters.AddWithValue("limit", limit);
        return await ReadBookingsAsync(command);
    }

    /// <summary>Takes the exclusive right to process the payment of a pending booking.</summary>
    public async Task<bool> TryLeaseAsync(Guid id, Guid token, TimeSpan duration)
    {
        await using var command = db.CreateCommand(
            """
            UPDATE bookings
            SET lease_token = @token, lease_until = now() + @duration, updated_at = now()
            WHERE id = @id AND status = 'pending' AND lease_until <= now()
            """);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("token", token);
        command.Parameters.AddWithValue("duration", duration);
        return await command.ExecuteNonQueryAsync() == 1;
    }

    /// <summary>Gives the lease back while the payment outcome is still unknown, so a retry can start at once.</summary>
    public async Task ReleaseLeaseAsync(Guid id, Guid token)
    {
        await using var command = db.CreateCommand(
            """
            UPDATE bookings SET lease_until = now(), updated_at = now()
            WHERE id = @id AND status = 'pending' AND lease_token = @token
            """);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("token", token);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>
    /// Confirms a paid booking. This does not depend on the lease: once the money is taken the
    /// booking is valid, and its seat has been held since the reservation.
    /// </summary>
    public async Task ConfirmAsync(Guid id, string chargeId)
    {
        await using var command = db.CreateCommand(
            """
            UPDATE bookings SET status = 'confirmed', charge_id = @charge, updated_at = now()
            WHERE id = @id AND status = 'pending'
            """);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("charge", chargeId);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>Records a decline, which frees the seat. Only the current lease holder may do this.</summary>
    public async Task DeclineAsync(Guid id, Guid token)
    {
        await using var command = db.CreateCommand(
            """
            UPDATE bookings SET status = 'declined', updated_at = now()
            WHERE id = @id AND status = 'pending' AND lease_token = @token
            """);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("token", token);
        await command.ExecuteNonQueryAsync();
    }

    private async Task<Booking?> FindByKeyAsync(string idempotencyKey)
    {
        await using var command = db.CreateCommand($"SELECT {BookingColumns} FROM bookings WHERE idempotency_key = @key");
        command.Parameters.AddWithValue("key", idempotencyKey);
        return (await ReadBookingsAsync(command)).SingleOrDefault();
    }

    private static async Task<List<Booking>> ReadBookingsAsync(NpgsqlCommand command)
    {
        var bookings = new List<Booking>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            bookings.Add(new Booking(
                reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetInt64(3), reader.GetString(4)));
        return bookings;
    }
}
