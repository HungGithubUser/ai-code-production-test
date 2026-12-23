using Npgsql;

namespace BookingService;

public static class BookingStatus
{
    /// <summary>A seat is held and the outcome of the payment is not yet known.</summary>
    public const string Pending = "pending";
    public const string Confirmed = "confirmed";

    // Final results without a booking. They are stored so that a repeated key gets the same answer.
    public const string Declined = "declined";
    public const string SoldOut = "sold_out";
    public const string UnknownEvent = "unknown_event";
}

public record Event(string Id, string Name, int Capacity, long PriceCents, long SeatsBooked);

public record Booking(string Id, string Key, string EventId, string CustomerId, long AmountCents, string Status);

/// <summary>
/// All database access. Both instances share the database, so all coordination happens here.
/// A pending booking is worked on by whoever holds its lease, so that only one charge
/// request per booking is in progress at a time.
/// </summary>
public class BookingStore(NpgsqlDataSource db)
{
    // Must be longer than the longest charge attempt (see PaymentClient).
    private const string Lease = "interval '30 seconds'";
    private const string Columns = "id, idempotency_key, event_id, customer_id, amount_cents, status";

    public async Task InitializeAsync()
    {
        await using var connection = await db.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();

        // The advisory lock stops two instances that start together from creating the tables at once.
        await using var command = new NpgsqlCommand("""
            SELECT pg_advisory_xact_lock(727274);

            CREATE TABLE IF NOT EXISTS events (
                id          text    PRIMARY KEY,
                name        text    NOT NULL,
                capacity    integer NOT NULL CHECK (capacity >= 0),
                price_cents bigint  NOT NULL CHECK (price_cents > 0)
            );

            CREATE TABLE IF NOT EXISTS bookings (
                id              text        PRIMARY KEY,
                idempotency_key text        NOT NULL UNIQUE,
                event_id        text        NOT NULL,
                customer_id     text        NOT NULL,
                amount_cents    bigint      NOT NULL,
                status          text        NOT NULL,
                charge_id       text,
                lease_until     timestamptz,
                next_retry_at   timestamptz NOT NULL DEFAULT now()
            );

            CREATE INDEX IF NOT EXISTS bookings_by_event ON bookings (event_id, status);
            CREATE INDEX IF NOT EXISTS bookings_pending ON bookings (next_retry_at) WHERE status = 'pending';
            """, connection, transaction);
        await command.ExecuteNonQueryAsync();
        await transaction.CommitAsync();
    }

    public async Task<string> CreateEventAsync(string name, int capacity, long priceCents)
    {
        var id = Guid.NewGuid().ToString("N");
        await using var command = db.CreateCommand(
            "INSERT INTO events (id, name, capacity, price_cents) VALUES (@id, @name, @capacity, @price)");
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("name", name);
        command.Parameters.AddWithValue("capacity", capacity);
        command.Parameters.AddWithValue("price", priceCents);
        await command.ExecuteNonQueryAsync();
        return id;
    }

    public async Task<Event?> FindEventAsync(string id)
    {
        await using var command = db.CreateCommand("""
            SELECT id, name, capacity, price_cents,
                   (SELECT count(*) FROM bookings WHERE event_id = events.id AND status = 'confirmed')
            FROM events WHERE id = @id
            """);
        command.Parameters.AddWithValue("id", id);
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync()
            ? new Event(reader.GetString(0), reader.GetString(1), reader.GetInt32(2), reader.GetInt64(3), reader.GetInt64(4))
            : null;
    }

    public async Task<Booking?> FindByKeyAsync(string key)
    {
        await using var command = db.CreateCommand($"SELECT {Columns} FROM bookings WHERE idempotency_key = @key");
        command.Parameters.AddWithValue("key", key);
        return (await ReadBookingsAsync(command)).SingleOrDefault();
    }

    /// <summary>
    /// Records the first request for a key and holds a seat if one is free.
    /// Owned is true when this call created a pending booking, so the caller holds its lease.
    /// </summary>
    public async Task<(Booking Booking, bool Owned)> ReserveAsync(string key, string eventId, string customerId)
    {
        await using var connection = await db.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();

        // Locking the event row makes "count the taken seats, then take one" atomic across instances.
        int? capacity = null;
        long price = 0;
        await using (var command = new NpgsqlCommand(
            "SELECT capacity, price_cents FROM events WHERE id = @event FOR UPDATE", connection, transaction))
        {
            command.Parameters.AddWithValue("event", eventId);
            await using var reader = await command.ExecuteReaderAsync();
            if (await reader.ReadAsync())
            {
                capacity = reader.GetInt32(0);
                price = reader.GetInt64(1);
            }
        }

        var status = BookingStatus.UnknownEvent;
        if (capacity is not null)
        {
            // Pending bookings count too: their customer may already have been charged.
            await using var command = new NpgsqlCommand(
                "SELECT count(*) FROM bookings WHERE event_id = @event AND status IN ('pending', 'confirmed')",
                connection, transaction);
            command.Parameters.AddWithValue("event", eventId);
            var taken = (long)(await command.ExecuteScalarAsync())!;
            status = taken < capacity ? BookingStatus.Pending : BookingStatus.SoldOut;
        }

        var booking = new Booking(Guid.NewGuid().ToString("N"), key, eventId, customerId, price, status);
        await using (var command = new NpgsqlCommand($"""
            INSERT INTO bookings ({Columns}, lease_until)
            VALUES (@id, @key, @event, @customer, @amount, @status, clock_timestamp() + {Lease})
            ON CONFLICT (idempotency_key) DO NOTHING
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("id", booking.Id);
            command.Parameters.AddWithValue("key", key);
            command.Parameters.AddWithValue("event", eventId);
            command.Parameters.AddWithValue("customer", customerId);
            command.Parameters.AddWithValue("amount", price);
            command.Parameters.AddWithValue("status", status);

            if (await command.ExecuteNonQueryAsync() == 1)
            {
                await transaction.CommitAsync();
                return (booking, status == BookingStatus.Pending);
            }
        }

        // Another request with the same key got there first.
        await transaction.RollbackAsync();
        return ((await FindByKeyAsync(key))!, false);
    }

    public async Task<bool> TryClaimAsync(string bookingId)
    {
        await using var command = db.CreateCommand($"""
            UPDATE bookings SET lease_until = clock_timestamp() + {Lease}
            WHERE id = @id AND status = 'pending'
              AND (lease_until IS NULL OR lease_until < clock_timestamp())
            """);
        command.Parameters.AddWithValue("id", bookingId);
        return await command.ExecuteNonQueryAsync() == 1;
    }

    /// <summary>Claims pending bookings that nobody is working on.</summary>
    public async Task<List<Booking>> ClaimAbandonedAsync()
    {
        await using var command = db.CreateCommand($"""
            UPDATE bookings SET lease_until = clock_timestamp() + {Lease}
            WHERE id IN (
                SELECT id FROM bookings
                WHERE status = 'pending' AND next_retry_at <= clock_timestamp()
                  AND (lease_until IS NULL OR lease_until < clock_timestamp())
                ORDER BY next_retry_at
                LIMIT 10
                FOR UPDATE SKIP LOCKED)
            RETURNING {Columns}
            """);
        return await ReadBookingsAsync(command);
    }

    public async Task FinishAsync(string bookingId, string status, string? chargeId)
    {
        await using var command = db.CreateCommand("""
            UPDATE bookings SET status = @status, charge_id = @charge, lease_until = NULL
            WHERE id = @id AND status = 'pending'
            """);
        command.Parameters.AddWithValue("id", bookingId);
        command.Parameters.AddWithValue("status", status);
        command.Parameters.AddWithValue("charge", (object?)chargeId ?? DBNull.Value);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>Gives up the lease after an attempt with an unknown outcome. The seat stays held.</summary>
    public async Task ReleaseAsync(string bookingId)
    {
        await using var command = db.CreateCommand("""
            UPDATE bookings SET lease_until = NULL, next_retry_at = clock_timestamp() + interval '10 seconds'
            WHERE id = @id AND status = 'pending'
            """);
        command.Parameters.AddWithValue("id", bookingId);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<List<Booking>> ReadBookingsAsync(NpgsqlCommand command)
    {
        var bookings = new List<Booking>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            bookings.Add(new Booking(
                reader.GetString(0), reader.GetString(1), reader.GetString(2),
                reader.GetString(3), reader.GetInt64(4), reader.GetString(5)));
        }
        return bookings;
    }
}
