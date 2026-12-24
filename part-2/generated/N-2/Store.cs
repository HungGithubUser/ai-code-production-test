using Npgsql;
using NpgsqlTypes;

namespace BookingService;

public static class BookingStatus
{
    /// <summary>Holds a seat; the payment outcome is not yet recorded.</summary>
    public const string Pending = "pending";
    public const string Confirmed = "confirmed";
    public const string Declined = "declined";
    public const string SoldOut = "sold_out";
    public const string EventNotFound = "event_not_found";
}

/// <summary>One row per idempotency key: the request and, once known, its result.</summary>
public sealed record Booking(Guid Id, Guid? EventId, string CustomerId, long AmountCents, string Status);

public sealed record Event(Guid Id, string Name, int Capacity, long PriceCents, long SeatsBooked);

public sealed class Store(NpgsqlDataSource db)
{
    /// <summary>How long one worker has the exclusive right to charge a pending booking.
    /// Must be comfortably longer than the payment provider timeout.</summary>
    private const string Lease = "interval '60 seconds'";

    private const string BookingColumns = "id, event_id, customer_id, amount_cents, status";

    public async Task CreateSchemaAsync(CancellationToken ct = default)
    {
        await using var connection = await db.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);

        // The advisory lock serializes instances that start at the same time.
        await using var command = new NpgsqlCommand("""
            SELECT pg_advisory_xact_lock(727274001);

            CREATE TABLE IF NOT EXISTS events (
                id          uuid PRIMARY KEY,
                name        text NOT NULL,
                capacity    integer NOT NULL CHECK (capacity >= 0),
                price_cents bigint NOT NULL CHECK (price_cents >= 0)
            );

            CREATE TABLE IF NOT EXISTS bookings (
                id              uuid PRIMARY KEY,
                idempotency_key text NOT NULL UNIQUE,
                event_id        uuid,
                customer_id     text NOT NULL,
                amount_cents    bigint NOT NULL,
                status          text NOT NULL,
                charge_id       text,
                lease_until     timestamptz NOT NULL
            );

            CREATE INDEX IF NOT EXISTS bookings_event ON bookings (event_id, status);
            CREATE INDEX IF NOT EXISTS bookings_pending ON bookings (lease_until) WHERE status = 'pending';
            """, connection, tx);
        await command.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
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

    public async Task<Event?> FindEventAsync(Guid id)
    {
        await using var command = db.CreateCommand("""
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

    public async Task<Booking?> FindByKeyAsync(string key)
    {
        await using var command = db.CreateCommand(
            $"SELECT {BookingColumns} FROM bookings WHERE idempotency_key = @key");
        command.Parameters.AddWithValue("key", key);
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync() ? Read(reader) : null;
    }

    /// <summary>
    /// Records a new request. If a seat is free it is held by a pending booking, leased to the caller.
    /// Returns null if nothing was recorded: either all remaining seats are held by payments still in
    /// progress, or another request with the same key got there first. The caller should look again.
    /// </summary>
    public async Task<Booking?> TryRecordAsync(string key, Guid? eventId, string customerId)
    {
        await using var connection = await db.OpenConnectionAsync();
        await using var tx = await connection.BeginTransactionAsync();

        var status = BookingStatus.EventNotFound;
        var capacity = 0;
        var price = 0L;

        if (eventId is { } id)
        {
            // The row lock serializes seat allocation per event across all instances.
            await using var lockEvent = new NpgsqlCommand(
                "SELECT capacity, price_cents FROM events WHERE id = @id FOR UPDATE", connection, tx);
            lockEvent.Parameters.AddWithValue("id", id);
            await using var reader = await lockEvent.ExecuteReaderAsync();
            if (await reader.ReadAsync())
            {
                capacity = reader.GetInt32(0);
                price = reader.GetInt64(1);
                status = BookingStatus.Pending;
            }
        }

        if (status == BookingStatus.Pending)
        {
            // A separate statement, so that it sees everything committed before the lock was granted.
            await using var count = new NpgsqlCommand("""
                SELECT count(*) FILTER (WHERE status = 'confirmed'),
                       count(*) FILTER (WHERE status = 'pending')
                FROM bookings WHERE event_id = @id
                """, connection, tx);
            count.Parameters.AddWithValue("id", eventId!.Value);
            await using var reader = await count.ExecuteReaderAsync();
            await reader.ReadAsync();
            var confirmed = reader.GetInt64(0);
            var pending = reader.GetInt64(1);

            if (confirmed >= capacity)
                status = BookingStatus.SoldOut;
            else if (confirmed + pending >= capacity)
                return null; // Not final: a held seat becomes free again if its payment is declined.
        }

        await using var insert = new NpgsqlCommand($"""
            INSERT INTO bookings (id, idempotency_key, event_id, customer_id, amount_cents, status, lease_until)
            VALUES (@id, @key, @event, @customer, @amount, @status, clock_timestamp() + {Lease})
            ON CONFLICT (idempotency_key) DO NOTHING
            """, connection, tx);
        var booking = new Booking(Guid.NewGuid(), eventId, customerId, price, status);
        insert.Parameters.AddWithValue("id", booking.Id);
        insert.Parameters.AddWithValue("key", key);
        insert.Parameters.AddWithValue("event", NpgsqlDbType.Uuid, (object?)eventId ?? DBNull.Value);
        insert.Parameters.AddWithValue("customer", customerId);
        insert.Parameters.AddWithValue("amount", price);
        insert.Parameters.AddWithValue("status", status);
        var inserted = await insert.ExecuteNonQueryAsync();
        await tx.CommitAsync();

        return inserted == 1 ? booking : null;
    }

    /// <summary>Takes over a pending booking that nobody is working on.</summary>
    public async Task<bool> TryClaimAsync(Guid bookingId)
    {
        await using var command = db.CreateCommand($"""
            UPDATE bookings SET lease_until = clock_timestamp() + {Lease}
            WHERE id = @id AND status = 'pending' AND lease_until <= clock_timestamp()
            """);
        command.Parameters.AddWithValue("id", bookingId);
        return await command.ExecuteNonQueryAsync() == 1;
    }

    /// <summary>Claims pending bookings that were left behind by a failed or crashed attempt.</summary>
    public async Task<List<Booking>> ClaimAbandonedAsync(int limit, CancellationToken ct)
    {
        await using var command = db.CreateCommand($"""
            UPDATE bookings SET lease_until = clock_timestamp() + {Lease}
            WHERE id IN (
                SELECT id FROM bookings
                WHERE status = 'pending' AND lease_until < clock_timestamp() - interval '5 seconds'
                ORDER BY lease_until
                LIMIT @limit
                FOR UPDATE SKIP LOCKED)
            RETURNING {BookingColumns}
            """);
        command.Parameters.AddWithValue("limit", limit);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var bookings = new List<Booking>();
        while (await reader.ReadAsync(ct))
            bookings.Add(Read(reader));
        return bookings;
    }

    public async Task ReleaseAsync(Guid bookingId)
    {
        await using var command = db.CreateCommand(
            "UPDATE bookings SET lease_until = clock_timestamp() WHERE id = @id AND status = 'pending'");
        command.Parameters.AddWithValue("id", bookingId);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>Records the payment outcome. A booking that already has one is left unchanged.</summary>
    public async Task CompleteAsync(Guid bookingId, string status, string? chargeId)
    {
        await using var command = db.CreateCommand(
            "UPDATE bookings SET status = @status, charge_id = @charge WHERE id = @id AND status = 'pending'");
        command.Parameters.AddWithValue("id", bookingId);
        command.Parameters.AddWithValue("status", status);
        command.Parameters.AddWithValue("charge", NpgsqlDbType.Text, (object?)chargeId ?? DBNull.Value);
        await command.ExecuteNonQueryAsync();
    }

    private static Booking Read(NpgsqlDataReader reader) => new(
        reader.GetGuid(0),
        reader.IsDBNull(1) ? null : reader.GetGuid(1),
        reader.GetString(2),
        reader.GetInt64(3),
        reader.GetString(4));
}
