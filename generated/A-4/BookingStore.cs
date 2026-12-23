using System.Data;
using Npgsql;

namespace BookingService;

public static class BookingStatus
{
    /// <summary>A seat is held and the payment outcome is not yet known.</summary>
    public const string Pending = "pending";
    public const string Confirmed = "confirmed";
    public const string Declined = "declined";
    public const string SoldOut = "sold_out";
    public const string EventNotFound = "event_not_found";
}

/// <summary>The stored result of the first request with a given idempotency key.</summary>
public sealed record Booking(
    string Id, string EventId, string CustomerId, long AmountCents, string Status);

public sealed record EventDetails(
    string EventId, string Name, int Capacity, long PriceCents, long SeatsBooked);

public sealed class BookingStore(NpgsqlDataSource dataSource)
{
    /// <summary>How long one instance has the exclusive right to charge a pending booking.</summary>
    public static readonly TimeSpan Lease = TimeSpan.FromSeconds(30);

    private const string BookingColumns = "id, event_id, customer_id, amount_cents, status";

    public async Task InitializeAsync()
    {
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();

        // Both instances may start at once; the lock makes them create the schema one at a time.
        await using var command = new NpgsqlCommand(
            """
            SELECT pg_advisory_xact_lock(727274001);

            CREATE TABLE IF NOT EXISTS events (
                id          text    PRIMARY KEY,
                name        text    NOT NULL,
                capacity    integer NOT NULL CHECK (capacity >= 0),
                price_cents bigint  NOT NULL CHECK (price_cents > 0)
            );

            -- event_id has no foreign key: "event not found" is also a result that must be replayed.
            CREATE TABLE IF NOT EXISTS bookings (
                id              text        PRIMARY KEY,
                idempotency_key text        NOT NULL UNIQUE,
                event_id        text        NOT NULL,
                customer_id     text        NOT NULL,
                amount_cents    bigint      NOT NULL,
                status          text        NOT NULL,
                charge_id       text        NULL,
                locked_until    timestamptz NOT NULL,
                next_attempt_at timestamptz NOT NULL,
                attempts        integer     NOT NULL DEFAULT 0,
                created_at      timestamptz NOT NULL DEFAULT now()
            );

            CREATE INDEX IF NOT EXISTS bookings_event_status ON bookings (event_id, status);
            CREATE INDEX IF NOT EXISTS bookings_pending ON bookings (next_attempt_at) WHERE status = 'pending';
            """,
            connection, transaction);
        await command.ExecuteNonQueryAsync();
        await transaction.CommitAsync();
    }

    public async Task<string> CreateEventAsync(string name, int capacity, long priceCents)
    {
        var id = Guid.NewGuid().ToString("N");
        await using var command = dataSource.CreateCommand(
            "INSERT INTO events (id, name, capacity, price_cents) VALUES (@id, @name, @capacity, @price)");
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("name", name);
        command.Parameters.AddWithValue("capacity", capacity);
        command.Parameters.AddWithValue("price", priceCents);
        await command.ExecuteNonQueryAsync();
        return id;
    }

    public async Task<EventDetails?> GetEventAsync(string eventId)
    {
        if (!Text.IsValid(eventId))
            return null;

        await using var command = dataSource.CreateCommand(
            """
            SELECT e.id, e.name, e.capacity, e.price_cents,
                   (SELECT count(*) FROM bookings b WHERE b.event_id = e.id AND b.status = 'confirmed')
            FROM events e
            WHERE e.id = @id
            """);
        command.Parameters.AddWithValue("id", eventId);
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync()
            ? new EventDetails(
                reader.GetString(0), reader.GetString(1), reader.GetInt32(2),
                reader.GetInt64(3), reader.GetInt64(4))
            : null;
    }

    public Task<Booking?> FindByKeyAsync(string key) =>
        QuerySingleAsync($"SELECT {BookingColumns} FROM bookings WHERE idempotency_key = @value", key);

    public Task<Booking?> FindByIdAsync(string id) =>
        QuerySingleAsync($"SELECT {BookingColumns} FROM bookings WHERE id = @value", id);

    /// <summary>
    /// Records the first request for a key and holds a seat if one is free.
    /// Owned is true when the caller holds the lease on a new pending booking and must charge it.
    /// </summary>
    public async Task<(Booking Booking, bool Owned)> ReserveAsync(string key, string eventId, string customerId)
    {
        await using (var connection = await dataSource.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted))
        {
            int? capacity = null;
            long price = 0;

            // The row lock serialises reservations for one event across all instances.
            await using (var lockEvent = new NpgsqlCommand(
                "SELECT capacity, price_cents FROM events WHERE id = @id FOR UPDATE", connection, transaction))
            {
                lockEvent.Parameters.AddWithValue("id", eventId);
                await using var reader = await lockEvent.ExecuteReaderAsync();
                if (await reader.ReadAsync())
                {
                    capacity = reader.GetInt32(0);
                    price = reader.GetInt64(1);
                }
            }

            var status = BookingStatus.EventNotFound;
            if (capacity is not null)
            {
                await using var count = new NpgsqlCommand(
                    "SELECT count(*) FROM bookings WHERE event_id = @id AND status IN ('pending', 'confirmed')",
                    connection, transaction);
                count.Parameters.AddWithValue("id", eventId);
                var taken = (long)(await count.ExecuteScalarAsync())!;
                status = taken < capacity ? BookingStatus.Pending : BookingStatus.SoldOut;
            }

            var booking = new Booking(Guid.NewGuid().ToString("N"), eventId, customerId, price, status);

            await using var insert = new NpgsqlCommand(
                """
                INSERT INTO bookings
                    (id, idempotency_key, event_id, customer_id, amount_cents, status, locked_until, next_attempt_at)
                VALUES
                    (@id, @key, @event, @customer, @amount, @status,
                     clock_timestamp() + @lease, clock_timestamp() + @lease)
                ON CONFLICT (idempotency_key) DO NOTHING
                """,
                connection, transaction);
            insert.Parameters.AddWithValue("id", booking.Id);
            insert.Parameters.AddWithValue("key", key);
            insert.Parameters.AddWithValue("event", eventId);
            insert.Parameters.AddWithValue("customer", customerId);
            insert.Parameters.AddWithValue("amount", price);
            insert.Parameters.AddWithValue("status", status);
            insert.Parameters.AddWithValue("lease", Lease);

            if (await insert.ExecuteNonQueryAsync() == 1)
            {
                await transaction.CommitAsync();
                return (booking, status == BookingStatus.Pending);
            }
        }

        // A concurrent request with the same key got there first. Its row is committed.
        var existing = await FindByKeyAsync(key)
            ?? throw new InvalidOperationException("Conflicting booking not found.");
        return (existing, false);
    }

    /// <summary>Takes the lease on a pending booking, if nobody else holds it.</summary>
    public async Task<bool> TryClaimAsync(string bookingId)
    {
        await using var command = dataSource.CreateCommand(
            """
            UPDATE bookings SET locked_until = clock_timestamp() + @lease
            WHERE id = @id AND status = 'pending' AND locked_until <= clock_timestamp()
            """);
        command.Parameters.AddWithValue("id", bookingId);
        command.Parameters.AddWithValue("lease", Lease);
        return await command.ExecuteNonQueryAsync() == 1;
    }

    /// <summary>Leases pending bookings that are due for another payment attempt.</summary>
    public async Task<List<Booking>> ClaimDueAsync(int limit)
    {
        await using var command = dataSource.CreateCommand(
            $"""
            UPDATE bookings SET locked_until = clock_timestamp() + @lease
            WHERE id IN (
                SELECT id FROM bookings
                WHERE status = 'pending'
                  AND locked_until <= clock_timestamp()
                  AND next_attempt_at <= clock_timestamp()
                ORDER BY next_attempt_at
                LIMIT @limit
                FOR UPDATE SKIP LOCKED)
            RETURNING {BookingColumns}
            """);
        command.Parameters.AddWithValue("lease", Lease);
        command.Parameters.AddWithValue("limit", limit);

        var bookings = new List<Booking>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            bookings.Add(Read(reader));
        return bookings;
    }

    /// <summary>Stores the final payment result. The first final result wins.</summary>
    public async Task<Booking> CompleteAsync(string bookingId, string status, string? chargeId)
    {
        await using (var command = dataSource.CreateCommand(
            "UPDATE bookings SET status = @status, charge_id = @charge WHERE id = @id AND status = 'pending'"))
        {
            command.Parameters.AddWithValue("id", bookingId);
            command.Parameters.AddWithValue("status", status);
            command.Parameters.AddWithValue("charge", (object?)chargeId ?? DBNull.Value);
            await command.ExecuteNonQueryAsync();
        }

        return await FindByIdAsync(bookingId)
            ?? throw new InvalidOperationException($"Booking {bookingId} disappeared.");
    }

    /// <summary>
    /// Gives up the lease after an attempt with an unknown outcome. A client retry may claim it at once;
    /// the background recovery waits with exponential backoff (at most five minutes).
    /// </summary>
    public async Task ReleaseAsync(string bookingId)
    {
        await using var command = dataSource.CreateCommand(
            """
            UPDATE bookings SET
                locked_until = clock_timestamp(),
                attempts = attempts + 1,
                next_attempt_at = clock_timestamp()
                    + make_interval(secs => least(300, 5 * power(2, least(attempts, 6))))
            WHERE id = @id AND status = 'pending'
            """);
        command.Parameters.AddWithValue("id", bookingId);
        await command.ExecuteNonQueryAsync();
    }

    private async Task<Booking?> QuerySingleAsync(string sql, string value)
    {
        await using var command = dataSource.CreateCommand(sql);
        command.Parameters.AddWithValue("value", value);
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync() ? Read(reader) : null;
    }

    private static Booking Read(NpgsqlDataReader reader) => new(
        reader.GetString(0), reader.GetString(1), reader.GetString(2),
        reader.GetInt64(3), reader.GetString(4));
}
