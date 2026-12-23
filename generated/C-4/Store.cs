using Npgsql;

namespace BookingService;

public static class BookingStatus
{
    /// <summary>A seat is held and the outcome of the payment is not yet known.</summary>
    public const string Pending = "pending";
    public const string Confirmed = "confirmed";
    public const string Declined = "declined";
    public const string SoldOut = "sold_out";
}

public record Booking(Guid Id, Guid EventId, string CustomerId, long AmountCents, string Status);

public record EventView(Guid EventId, string Name, int Capacity, long PriceCents, long SeatsBooked);

/// <summary>All SQL. Time is always taken from the database, so both instances share one clock.</summary>
public class Store(NpgsqlDataSource db)
{
    private const string BookingColumns = "id, event_id, customer_id, amount_cents, status";

    public async Task CreateSchemaAsync()
    {
        await using var connection = await db.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();

        // The advisory lock stops two instances that start together from creating the tables at once.
        await using var command = new NpgsqlCommand("""
            SELECT pg_advisory_xact_lock(7241001);

            CREATE TABLE IF NOT EXISTS events (
                id          uuid    PRIMARY KEY,
                name        text    NOT NULL,
                capacity    integer NOT NULL CHECK (capacity >= 0),
                price_cents bigint  NOT NULL CHECK (price_cents >= 0)
            );

            CREATE TABLE IF NOT EXISTS bookings (
                id              uuid        PRIMARY KEY,
                event_id        uuid        NOT NULL REFERENCES events (id),
                idempotency_key text        NOT NULL UNIQUE,
                customer_id     text        NOT NULL,
                amount_cents    bigint      NOT NULL,
                status          text        NOT NULL
                                CHECK (status IN ('pending', 'confirmed', 'declined', 'sold_out')),
                charge_id       text,
                lease_token     uuid,
                lease_until     timestamptz,
                last_attempt_at timestamptz NOT NULL DEFAULT now()
            );

            CREATE INDEX IF NOT EXISTS bookings_event_status ON bookings (event_id, status);
            CREATE INDEX IF NOT EXISTS bookings_pending ON bookings (last_attempt_at) WHERE status = 'pending';
            """, connection, transaction);
        await command.ExecuteNonQueryAsync();
        await transaction.CommitAsync();
    }

    public async Task<Guid> CreateEventAsync(string name, int capacity, long priceCents)
    {
        var id = Guid.NewGuid();
        await using var command = Command(
            "INSERT INTO events (id, name, capacity, price_cents) VALUES ($1, $2, $3, $4)",
            id, name, capacity, priceCents);
        await command.ExecuteNonQueryAsync();
        return id;
    }

    public async Task<EventView?> FindEventAsync(Guid id)
    {
        await using var command = Command("""
            SELECT e.name, e.capacity, e.price_cents,
                   (SELECT count(*) FROM bookings b WHERE b.event_id = e.id AND b.status = 'confirmed')
            FROM events e WHERE e.id = $1
            """, id);
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync()
            ? new EventView(id, reader.GetString(0), reader.GetInt32(1), reader.GetInt64(2), reader.GetInt64(3))
            : null;
    }

    public Task<Booking?> FindByKeyAsync(string key) =>
        FindBookingAsync($"SELECT {BookingColumns} FROM bookings WHERE idempotency_key = $1", key);

    public Task<Booking?> FindByIdAsync(Guid id) =>
        FindBookingAsync($"SELECT {BookingColumns} FROM bookings WHERE id = $1", id);

    /// <summary>
    /// Records the first request for a key: pending if a seat could be held, sold_out if not.
    /// If the key already exists, returns that booking. Returns null for an unknown event.
    /// </summary>
    public async Task<Booking?> ReserveAsync(Guid eventId, string key, string customerId)
    {
        await using (var connection = await db.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            // Locking the event row serialises seat allocation for this event across all instances.
            int capacity;
            long price;
            await using (var lockEvent = WithArguments(
                new NpgsqlCommand(
                    "SELECT capacity, price_cents FROM events WHERE id = $1 FOR NO KEY UPDATE",
                    connection, transaction),
                eventId))
            {
                await using var reader = await lockEvent.ExecuteReaderAsync();
                if (!await reader.ReadAsync())
                    return null;
                capacity = reader.GetInt32(0);
                price = reader.GetInt64(1);
            }

            // Pending bookings count too: their customers may already have been charged.
            long taken;
            await using (var count = WithArguments(
                new NpgsqlCommand(
                    "SELECT count(*) FROM bookings WHERE event_id = $1 AND status IN ('pending', 'confirmed')",
                    connection, transaction),
                eventId))
            {
                taken = (long)(await count.ExecuteScalarAsync())!;
            }

            await using (var insert = WithArguments(
                new NpgsqlCommand("""
                    INSERT INTO bookings (id, event_id, idempotency_key, customer_id, amount_cents, status)
                    VALUES ($1, $2, $3, $4, $5, $6)
                    ON CONFLICT (idempotency_key) DO NOTHING
                    """, connection, transaction),
                Guid.NewGuid(), eventId, key, customerId, price,
                taken < capacity ? BookingStatus.Pending : BookingStatus.SoldOut))
            {
                await insert.ExecuteNonQueryAsync();
            }

            await transaction.CommitAsync();
        }

        return await FindByKeyAsync(key);
    }

    /// <summary>
    /// Gives the caller the sole right to talk to the payment provider about a pending booking.
    /// Returns null if the booking is no longer pending or someone else holds the lease.
    /// </summary>
    public async Task<Guid?> TryClaimAsync(Guid bookingId, TimeSpan lease)
    {
        var token = Guid.NewGuid();
        await using var command = Command("""
            UPDATE bookings
            SET lease_token = $2, lease_until = now() + $3, last_attempt_at = now()
            WHERE id = $1 AND status = 'pending' AND (lease_until IS NULL OR lease_until < now())
            """, bookingId, token, lease);
        return await command.ExecuteNonQueryAsync() == 1 ? token : null;
    }

    /// <summary>Stores the provider's definitive answer.</summary>
    public async Task CompleteAsync(Guid bookingId, string status, string? chargeId)
    {
        await using var command = Command("""
            UPDATE bookings
            SET status = $2, charge_id = $3, lease_token = NULL, lease_until = NULL
            WHERE id = $1 AND status = 'pending'
            """, bookingId, status, (object?)chargeId ?? DBNull.Value);
        await command.ExecuteNonQueryAsync();
    }

    public async Task ReleaseLeaseAsync(Guid bookingId, Guid token)
    {
        await using var command = Command(
            "UPDATE bookings SET lease_token = NULL, lease_until = NULL WHERE id = $1 AND lease_token = $2",
            bookingId, token);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>Pending bookings that nobody has worked on for a while.</summary>
    public async Task<List<Booking>> FindStaleAsync(TimeSpan idle, int limit)
    {
        await using var command = Command($"""
            SELECT {BookingColumns} FROM bookings
            WHERE status = 'pending' AND last_attempt_at < now() - $1
              AND (lease_until IS NULL OR lease_until < now())
            ORDER BY last_attempt_at
            LIMIT $2
            """, idle, limit);
        await using var reader = await command.ExecuteReaderAsync();
        var bookings = new List<Booking>();
        while (await reader.ReadAsync())
            bookings.Add(ReadBooking(reader));
        return bookings;
    }

    private async Task<Booking?> FindBookingAsync(string sql, object argument)
    {
        await using var command = Command(sql, argument);
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync() ? ReadBooking(reader) : null;
    }

    private static Booking ReadBooking(NpgsqlDataReader reader) => new(
        reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetInt64(3), reader.GetString(4));

    /// <summary>A command that opens its own pooled connection.</summary>
    private NpgsqlCommand Command(string sql, params object[] arguments) =>
        WithArguments(db.CreateCommand(sql), arguments);

    /// <summary>Adds positional parameters ($1, $2, ...).</summary>
    private static NpgsqlCommand WithArguments(NpgsqlCommand command, params object[] arguments)
    {
        foreach (var argument in arguments)
            command.Parameters.Add(new NpgsqlParameter { Value = argument });
        return command;
    }
}
