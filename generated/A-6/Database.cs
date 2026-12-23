using Npgsql;

namespace BookingService;

public static class BookingStatus
{
    /// <summary>Holds a seat; the payment outcome is not yet known.</summary>
    public const string Pending = "pending";
    public const string Confirmed = "confirmed";
    public const string Declined = "declined";
    public const string SoldOut = "sold_out";
    public const string EventNotFound = "event_not_found";
}

public sealed record Booking(Guid Id, string EventId, string CustomerId, string Status, long AmountCents);

public sealed record EventDetails(Guid Id, string Name, int Capacity, long PriceCents, long SeatsBooked);

/// <summary>Result of trying to reserve. A null booking means: all free seats are held by payments in progress.</summary>
public sealed record Reservation(Booking? Booking, bool OwnsLease);

public sealed class Database(NpgsqlDataSource dataSource)
{
    private const string BookingColumns = "id, event_id, customer_id, status, amount_cents";

    public async Task InitializeAsync()
    {
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();

        // The advisory lock stops two instances that start together from racing on CREATE.
        await using var command = new NpgsqlCommand("""
            SELECT pg_advisory_xact_lock(727001);

            CREATE TABLE IF NOT EXISTS events (
                id          uuid    PRIMARY KEY,
                name        text    NOT NULL,
                capacity    integer NOT NULL CHECK (capacity >= 0),
                price_cents bigint  NOT NULL CHECK (price_cents >= 0)
            );

            -- One row per idempotency key, including requests that were refused.
            CREATE TABLE IF NOT EXISTS bookings (
                id              uuid        PRIMARY KEY,
                idempotency_key text        NOT NULL UNIQUE,
                event_id        text        NOT NULL,
                customer_id     text        NOT NULL,
                status          text        NOT NULL
                    CHECK (status IN ('pending', 'confirmed', 'declined', 'sold_out', 'event_not_found')),
                amount_cents    bigint      NOT NULL,
                charge_id       text        NULL,
                lease_until     timestamptz NOT NULL,
                created_at      timestamptz NOT NULL DEFAULT now()
            );

            CREATE INDEX IF NOT EXISTS bookings_event_status ON bookings (event_id, status);
            CREATE INDEX IF NOT EXISTS bookings_pending ON bookings (lease_until) WHERE status = 'pending';
            """, connection, transaction);
        await command.ExecuteNonQueryAsync();
        await transaction.CommitAsync();
    }

    public async Task<Guid> CreateEventAsync(string name, int capacity, long priceCents)
    {
        var id = Guid.NewGuid();
        await using var command = dataSource.CreateCommand(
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
        await using var command = dataSource.CreateCommand("""
            SELECT name, capacity, price_cents,
                   (SELECT count(*) FROM bookings WHERE event_id = @event AND status = 'confirmed')
            FROM events WHERE id = @id
            """);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("event", id.ToString());
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync()
            ? new EventDetails(id, reader.GetString(0), reader.GetInt32(1), reader.GetInt64(2), reader.GetInt64(3))
            : null;
    }

    public async Task<Booking?> FindByKeyAsync(string key)
    {
        await using var command = dataSource.CreateCommand(
            $"SELECT {BookingColumns} FROM bookings WHERE idempotency_key = @key");
        command.Parameters.AddWithValue("key", key);
        return await ReadSingleAsync(command);
    }

    /// <summary>
    /// Records the first request for a key. The event row lock serialises reservations per event
    /// across both instances, so pending plus confirmed bookings never exceed capacity.
    /// </summary>
    public async Task<Reservation> ReserveAsync(string key, string eventId, string customerId, int leaseSeconds)
    {
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();

        var status = BookingStatus.EventNotFound;
        long amount = 0;

        if (Guid.TryParse(eventId, out var id))
        {
            int? capacity = null;
            await using (var lockEvent = new NpgsqlCommand(
                "SELECT capacity, price_cents FROM events WHERE id = @id FOR UPDATE", connection, transaction))
            {
                lockEvent.Parameters.AddWithValue("id", id);
                await using var reader = await lockEvent.ExecuteReaderAsync();
                if (await reader.ReadAsync())
                {
                    capacity = reader.GetInt32(0);
                    amount = reader.GetInt64(1);
                }
            }

            if (capacity is not null)
            {
                // A separate statement, so that it sees everything committed before the lock was granted.
                await using var count = new NpgsqlCommand("""
                    SELECT count(*) FILTER (WHERE status = 'confirmed'), count(*)
                    FROM bookings WHERE event_id = @event AND status IN ('pending', 'confirmed')
                    """, connection, transaction);
                count.Parameters.AddWithValue("event", eventId);
                await using var reader = await count.ExecuteReaderAsync();
                await reader.ReadAsync();
                var confirmed = reader.GetInt64(0);
                var taken = reader.GetInt64(1);

                if (confirmed >= capacity)
                {
                    status = BookingStatus.SoldOut;
                }
                else if (taken >= capacity)
                {
                    // A held seat may still be released by a decline, so "sold out" is not yet final.
                    // This request may itself be one of the holders (same key sent twice).
                    return new Reservation(null, false);
                }
                else
                {
                    status = BookingStatus.Pending;
                }
            }
        }

        await using var insert = new NpgsqlCommand($"""
            INSERT INTO bookings (id, idempotency_key, event_id, customer_id, status, amount_cents, lease_until)
            VALUES (@id, @key, @event, @customer, @status, @amount, clock_timestamp() + make_interval(secs => @lease))
            ON CONFLICT (idempotency_key) DO NOTHING
            RETURNING {BookingColumns}
            """, connection, transaction);
        insert.Parameters.AddWithValue("id", Guid.NewGuid());
        insert.Parameters.AddWithValue("key", key);
        insert.Parameters.AddWithValue("event", eventId);
        insert.Parameters.AddWithValue("customer", customerId);
        insert.Parameters.AddWithValue("status", status);
        insert.Parameters.AddWithValue("amount", amount);
        insert.Parameters.AddWithValue("lease", (double)leaseSeconds);

        // Null here means a concurrent request with the same key got in first.
        var booking = await ReadSingleAsync(insert);
        await transaction.CommitAsync();
        return new Reservation(booking, booking?.Status == BookingStatus.Pending);
    }

    /// <summary>Takes the right to call the payment provider for a pending booking.</summary>
    public async Task<bool> TryClaimAsync(Guid id, int leaseSeconds)
    {
        await using var command = dataSource.CreateCommand("""
            UPDATE bookings SET lease_until = clock_timestamp() + make_interval(secs => @lease)
            WHERE id = @id AND status = 'pending' AND lease_until <= clock_timestamp()
            """);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("lease", (double)leaseSeconds);
        return await command.ExecuteNonQueryAsync() == 1;
    }

    /// <summary>Claims pending bookings that no request has worked on for a while.</summary>
    public async Task<List<Booking>> ClaimAbandonedAsync(int idleSeconds, int leaseSeconds, int limit)
    {
        await using var command = dataSource.CreateCommand($"""
            UPDATE bookings SET lease_until = clock_timestamp() + make_interval(secs => @lease)
            WHERE id IN (
                SELECT id FROM bookings
                WHERE status = 'pending' AND lease_until < clock_timestamp() - make_interval(secs => @idle)
                ORDER BY lease_until
                LIMIT @limit
                FOR UPDATE SKIP LOCKED)
            RETURNING {BookingColumns}
            """);
        command.Parameters.AddWithValue("lease", (double)leaseSeconds);
        command.Parameters.AddWithValue("idle", (double)idleSeconds);
        command.Parameters.AddWithValue("limit", limit);

        var bookings = new List<Booking>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            bookings.Add(Map(reader));
        }

        return bookings;
    }

    /// <summary>Moves a pending booking to its final status. A final status is never changed.</summary>
    public async Task CompleteAsync(Guid id, string status, string? chargeId)
    {
        await using var command = dataSource.CreateCommand(
            "UPDATE bookings SET status = @status, charge_id = @charge WHERE id = @id AND status = 'pending'");
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("status", status);
        command.Parameters.AddWithValue("charge", (object?)chargeId ?? DBNull.Value);
        await command.ExecuteNonQueryAsync();
    }

    public async Task ReleaseLeaseAsync(Guid id)
    {
        await using var command = dataSource.CreateCommand(
            "UPDATE bookings SET lease_until = clock_timestamp() WHERE id = @id AND status = 'pending'");
        command.Parameters.AddWithValue("id", id);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<Booking?> ReadSingleAsync(NpgsqlCommand command)
    {
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync() ? Map(reader) : null;
    }

    private static Booking Map(NpgsqlDataReader reader) =>
        new(reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetInt64(4));
}
