using Npgsql;

namespace BookingService;

public static class BookingStatus
{
    /// <summary>Holds a seat; the payment outcome is not yet known.</summary>
    public const string Pending = "pending";

    /// <summary>Holds a seat; paid.</summary>
    public const string Confirmed = "confirmed";

    // Final outcomes that hold no seat. Stored so that a repeated key gets the same answer.
    public const string Declined = "declined";
    public const string SoldOut = "sold_out";
    public const string UnknownEvent = "unknown_event";
}

public record Booking(string Id, string EventId, string CustomerId, long PriceCents, string Status);

public record EventView(string EventId, string Name, int Capacity, long PriceCents, long SeatsBooked);

/// <summary>All database access. State shared between the instances lives only here.</summary>
public class BookingStore(NpgsqlDataSource db)
{
    public async Task CreateSchemaAsync()
    {
        // The advisory lock stops two instances that start together from racing on CREATE.
        const string sql = """
            SELECT pg_advisory_xact_lock(727274);

            CREATE TABLE IF NOT EXISTS events (
                id          text PRIMARY KEY,
                name        text NOT NULL,
                capacity    integer NOT NULL CHECK (capacity >= 0),
                price_cents bigint NOT NULL CHECK (price_cents >= 0)
            );

            -- One row per idempotency key. event_id has no foreign key because
            -- "unknown event" is also a result that has to be remembered.
            CREATE TABLE IF NOT EXISTS bookings (
                id              text PRIMARY KEY,
                idempotency_key text NOT NULL UNIQUE,
                event_id        text NOT NULL,
                customer_id     text NOT NULL,
                price_cents     bigint NOT NULL,
                status          text NOT NULL,
                charge_id       text,
                lease_owner     uuid,
                lease_until     timestamptz,
                last_attempt_at timestamptz NOT NULL DEFAULT now()
            );

            CREATE INDEX IF NOT EXISTS bookings_seats ON bookings (event_id)
                WHERE status IN ('pending', 'confirmed');

            CREATE INDEX IF NOT EXISTS bookings_pending ON bookings (last_attempt_at)
                WHERE status = 'pending';
            """;

        await using var connection = await db.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        await command.ExecuteNonQueryAsync();
        await transaction.CommitAsync();
    }

    public async Task<string> CreateEventAsync(string name, int capacity, long priceCents)
    {
        var id = Guid.NewGuid().ToString("N");
        await using var command = db.CreateCommand(
            "INSERT INTO events (id, name, capacity, price_cents) VALUES ($1, $2, $3, $4)");
        command.Parameters.Add(new() { Value = id });
        command.Parameters.Add(new() { Value = name });
        command.Parameters.Add(new() { Value = capacity });
        command.Parameters.Add(new() { Value = priceCents });
        await command.ExecuteNonQueryAsync();
        return id;
    }

    public async Task<EventView?> GetEventAsync(string eventId)
    {
        await using var command = db.CreateCommand("""
            SELECT id, name, capacity, price_cents,
                   (SELECT count(*) FROM bookings WHERE event_id = events.id AND status = 'confirmed')
            FROM events WHERE id = $1
            """);
        command.Parameters.Add(new() { Value = eventId });
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync()
            ? new EventView(reader.GetString(0), reader.GetString(1), reader.GetInt32(2), reader.GetInt64(3), reader.GetInt64(4))
            : null;
    }

    public async Task<Booking?> FindByKeyAsync(string idempotencyKey)
    {
        await using var command = db.CreateCommand(
            "SELECT id, event_id, customer_id, price_cents, status FROM bookings WHERE idempotency_key = $1");
        command.Parameters.Add(new() { Value = idempotencyKey });
        return await ReadBookingAsync(command);
    }

    public async Task<Booking?> FindByIdAsync(string bookingId)
    {
        await using var command = db.CreateCommand(
            "SELECT id, event_id, customer_id, price_cents, status FROM bookings WHERE id = $1");
        command.Parameters.Add(new() { Value = bookingId });
        return await ReadBookingAsync(command);
    }

    /// <summary>
    /// Records the first request for a key and, if a seat is free, holds it. Does nothing
    /// if the key already exists. The seat is taken before any money is, so a successful
    /// payment always has a seat.
    /// </summary>
    public async Task ReserveAsync(string idempotencyKey, string eventId, string customerId)
    {
        await using var connection = await db.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();

        var status = BookingStatus.UnknownEvent;
        var capacity = 0;
        long priceCents = 0;

        // The row lock serialises reservations per event, across both instances.
        await using (var lockEvent = new NpgsqlCommand(
            "SELECT capacity, price_cents FROM events WHERE id = $1 FOR UPDATE", connection, transaction))
        {
            lockEvent.Parameters.Add(new() { Value = eventId });
            await using var reader = await lockEvent.ExecuteReaderAsync();
            if (await reader.ReadAsync())
            {
                status = BookingStatus.Pending;
                capacity = reader.GetInt32(0);
                priceCents = reader.GetInt64(1);
            }
        }

        if (status == BookingStatus.Pending)
        {
            // A separate statement, so it sees everything committed before we got the lock.
            await using var count = new NpgsqlCommand(
                "SELECT count(*) FROM bookings WHERE event_id = $1 AND status IN ('pending', 'confirmed')",
                connection, transaction);
            count.Parameters.Add(new() { Value = eventId });
            if ((long)(await count.ExecuteScalarAsync())! >= capacity)
            {
                status = BookingStatus.SoldOut;
            }
        }

        await using (var insert = new NpgsqlCommand("""
            INSERT INTO bookings (id, idempotency_key, event_id, customer_id, price_cents, status)
            VALUES ($1, $2, $3, $4, $5, $6)
            ON CONFLICT (idempotency_key) DO NOTHING
            """, connection, transaction))
        {
            insert.Parameters.Add(new() { Value = Guid.NewGuid().ToString("N") });
            insert.Parameters.Add(new() { Value = idempotencyKey });
            insert.Parameters.Add(new() { Value = eventId });
            insert.Parameters.Add(new() { Value = customerId });
            insert.Parameters.Add(new() { Value = priceCents });
            insert.Parameters.Add(new() { Value = status });
            await insert.ExecuteNonQueryAsync();
        }

        await transaction.CommitAsync();
    }

    /// <summary>
    /// Gives the caller the exclusive right to charge a pending booking. The lease expires,
    /// so a booking is not stuck when the instance holding it dies.
    /// </summary>
    public async Task<bool> TryClaimAsync(string bookingId, Guid owner)
    {
        await using var command = db.CreateCommand("""
            UPDATE bookings
            SET lease_owner = $2, lease_until = now() + interval '30 seconds', last_attempt_at = now()
            WHERE id = $1 AND status = 'pending' AND (lease_until IS NULL OR lease_until < now())
            """);
        command.Parameters.Add(new() { Value = bookingId });
        command.Parameters.Add(new() { Value = owner });
        return await command.ExecuteNonQueryAsync() == 1;
    }

    /// <summary>Not restricted to the lease holder: money that was taken is always a booking.</summary>
    public async Task ConfirmAsync(string bookingId, string? chargeId)
    {
        await using var command = db.CreateCommand(
            "UPDATE bookings SET status = 'confirmed', charge_id = $2 WHERE id = $1 AND status = 'pending'");
        command.Parameters.Add(new() { Value = bookingId });
        command.Parameters.Add(new() { Value = (object?)chargeId ?? DBNull.Value });
        await command.ExecuteNonQueryAsync();
    }

    public async Task DeclineAsync(string bookingId, Guid owner)
    {
        await using var command = db.CreateCommand(
            "UPDATE bookings SET status = 'declined' WHERE id = $1 AND status = 'pending' AND lease_owner = $2");
        command.Parameters.Add(new() { Value = bookingId });
        command.Parameters.Add(new() { Value = owner });
        await command.ExecuteNonQueryAsync();
    }

    public async Task ReleaseClaimAsync(string bookingId, Guid owner)
    {
        await using var command = db.CreateCommand(
            "UPDATE bookings SET lease_owner = NULL, lease_until = NULL WHERE id = $1 AND lease_owner = $2");
        command.Parameters.Add(new() { Value = bookingId });
        command.Parameters.Add(new() { Value = owner });
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>Pending bookings that nobody has worked on for a while.</summary>
    public async Task<List<Booking>> FindAbandonedAsync()
    {
        await using var command = db.CreateCommand("""
            SELECT id, event_id, customer_id, price_cents, status FROM bookings
            WHERE status = 'pending'
              AND last_attempt_at < now() - interval '15 seconds'
              AND (lease_until IS NULL OR lease_until < now())
            ORDER BY last_attempt_at
            LIMIT 50
            """);
        await using var reader = await command.ExecuteReaderAsync();
        var bookings = new List<Booking>();
        while (await reader.ReadAsync())
        {
            bookings.Add(Map(reader));
        }
        return bookings;
    }

    private static async Task<Booking?> ReadBookingAsync(NpgsqlCommand command)
    {
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync() ? Map(reader) : null;
    }

    private static Booking Map(NpgsqlDataReader reader) =>
        new(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetInt64(3), reader.GetString(4));
}
