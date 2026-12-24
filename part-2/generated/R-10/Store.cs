using Npgsql;
using NpgsqlTypes;

namespace BookingService;

public static class BookingStatus
{
    // Pending holds a seat. All other statuses are final and are the saved answer for the key.
    public const string Pending = "pending";
    public const string Confirmed = "confirmed";
    public const string Declined = "declined";
    public const string SoldOut = "sold_out";
    public const string EventNotFound = "event_not_found";
}

public sealed record Booking(
    Guid Id,
    Guid? EventId,
    string CustomerId,
    long AmountCents,
    string Status,
    int ChargeAttempt);

public sealed record Event(Guid Id, string Name, int Capacity, long PriceCents, long SeatsBooked);

public sealed class Store(NpgsqlDataSource db)
{
    private const string BookingColumns = "id, event_id, customer_id, amount_cents, status, charge_attempt";

    public async Task CreateSchemaAsync(CancellationToken ct)
    {
        await using var connection = await db.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);

        // Both instances may start at once; CREATE ... IF NOT EXISTS alone can still collide.
        await using var command = new NpgsqlCommand("""
            SELECT pg_advisory_xact_lock(727100451);

            CREATE TABLE IF NOT EXISTS events (
                id          uuid    PRIMARY KEY,
                name        text    NOT NULL,
                capacity    integer NOT NULL CHECK (capacity >= 0),
                price_cents bigint  NOT NULL CHECK (price_cents >= 0)
            );

            CREATE TABLE IF NOT EXISTS bookings (
                id                uuid        PRIMARY KEY,
                idempotency_key   text        NOT NULL UNIQUE,
                event_id          uuid        REFERENCES events (id),
                customer_id       text        NOT NULL,
                amount_cents      bigint      NOT NULL,
                status            text        NOT NULL,
                charge_id         text,
                charge_attempt    integer     NOT NULL DEFAULT 1,
                lease_token       uuid,
                lease_until       timestamptz,
                next_reconcile_at timestamptz NOT NULL,
                created_at        timestamptz NOT NULL DEFAULT now()
            );

            CREATE INDEX IF NOT EXISTS bookings_event ON bookings (event_id, status);
            CREATE INDEX IF NOT EXISTS bookings_pending ON bookings (next_reconcile_at) WHERE status = 'pending';
            """, connection, transaction);
        await command.ExecuteNonQueryAsync(ct);
        await transaction.CommitAsync(ct);
    }

    public async Task<Guid> CreateEventAsync(string name, int capacity, long priceCents, CancellationToken ct)
    {
        var id = Guid.NewGuid();
        await using var command = db.CreateCommand(
            "INSERT INTO events (id, name, capacity, price_cents) VALUES (@id, @name, @capacity, @price)");
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("name", name);
        command.Parameters.AddWithValue("capacity", capacity);
        command.Parameters.AddWithValue("price", priceCents);
        await command.ExecuteNonQueryAsync(ct);
        return id;
    }

    public async Task<Event?> FindEventAsync(Guid id, CancellationToken ct)
    {
        await using var command = db.CreateCommand("""
            SELECT name, capacity, price_cents,
                   (SELECT count(*) FROM bookings WHERE event_id = events.id AND status = 'confirmed')
            FROM events WHERE id = @id
            """);
        command.Parameters.AddWithValue("id", id);
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct)
            ? new Event(id, reader.GetString(0), reader.GetInt32(1), reader.GetInt64(2), reader.GetInt64(3))
            : null;
    }

    public async Task<Booking?> FindByKeyAsync(string key, CancellationToken ct)
    {
        await using var command = db.CreateCommand(
            $"SELECT {BookingColumns} FROM bookings WHERE idempotency_key = @key");
        command.Parameters.AddWithValue("key", key);
        return await ReadBookingAsync(command, ct);
    }

    public async Task<Booking?> FindByIdAsync(Guid id, CancellationToken ct)
    {
        await using var command = db.CreateCommand($"SELECT {BookingColumns} FROM bookings WHERE id = @id");
        command.Parameters.AddWithValue("id", id);
        return await ReadBookingAsync(command, ct);
    }

    /// <summary>
    /// Records the first request for a key, holding a seat if one is free. Returns null, and records
    /// nothing, when the remaining seats are held by payments that have not finished yet.
    /// </summary>
    public async Task<Booking?> ReserveAsync(string key, Guid? eventId, string customerId, CancellationToken ct)
    {
        await using var connection = await db.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);

        var status = BookingStatus.EventNotFound;
        Guid? knownEventId = null;
        var capacity = 0;
        long price = 0;

        if (eventId is not null)
        {
            // The row lock serialises seat allocation per event, across both instances.
            await using var lockEvent = new NpgsqlCommand(
                "SELECT capacity, price_cents FROM events WHERE id = @id FOR UPDATE", connection, transaction);
            lockEvent.Parameters.AddWithValue("id", eventId.Value);
            await using var reader = await lockEvent.ExecuteReaderAsync(ct);
            if (await reader.ReadAsync(ct))
            {
                knownEventId = eventId;
                capacity = reader.GetInt32(0);
                price = reader.GetInt64(1);
            }
        }

        if (knownEventId is not null)
        {
            await using var count = new NpgsqlCommand("""
                SELECT count(*) FILTER (WHERE status = 'confirmed'),
                       count(*) FILTER (WHERE status = 'pending')
                FROM bookings WHERE event_id = @id
                """, connection, transaction);
            count.Parameters.AddWithValue("id", knownEventId.Value);
            await using var reader = await count.ExecuteReaderAsync(ct);
            await reader.ReadAsync(ct);
            var confirmed = reader.GetInt64(0);
            var pending = reader.GetInt64(1);

            if (confirmed >= capacity)
                status = BookingStatus.SoldOut;
            else if (confirmed + pending >= capacity)
                return null;
            else
                status = BookingStatus.Pending;
        }

        Booking? inserted;
        await using (var insert = new NpgsqlCommand($"""
            INSERT INTO bookings (id, idempotency_key, event_id, customer_id, amount_cents, status, next_reconcile_at)
            VALUES (@id, @key, @event, @customer, @amount, @status, now() + interval '60 seconds')
            ON CONFLICT (idempotency_key) DO NOTHING
            RETURNING {BookingColumns}
            """, connection, transaction))
        {
            insert.Parameters.AddWithValue("id", Guid.NewGuid());
            insert.Parameters.AddWithValue("key", key);
            insert.Parameters.Add(new NpgsqlParameter("event", NpgsqlDbType.Uuid)
            {
                Value = knownEventId is null ? DBNull.Value : knownEventId.Value,
            });
            insert.Parameters.AddWithValue("customer", customerId);
            insert.Parameters.AddWithValue("amount", price);
            insert.Parameters.AddWithValue("status", status);
            inserted = await ReadBookingAsync(insert, ct);
        }

        await transaction.CommitAsync(ct);
        // No row inserted means another request with this key got there first.
        return inserted ?? await FindByKeyAsync(key, ct);
    }

    /// <summary>Takes exclusive ownership of a pending booking's payment for a limited time.</summary>
    public async Task<Booking?> ClaimAsync(Guid id, Guid leaseToken, CancellationToken ct)
    {
        await using var command = db.CreateCommand($"""
            UPDATE bookings SET lease_token = @token, lease_until = now() + interval '60 seconds'
            WHERE id = @id AND status = 'pending' AND (lease_until IS NULL OR lease_until < now())
            RETURNING {BookingColumns}
            """);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("token", leaseToken);
        return await ReadBookingAsync(command, ct);
    }

    public async Task ReleaseAsync(Guid id, Guid leaseToken)
    {
        await using var command = db.CreateCommand("""
            UPDATE bookings SET lease_token = NULL, lease_until = NULL,
                                next_reconcile_at = now() + interval '30 seconds'
            WHERE id = @id AND lease_token = @token
            """);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("token", leaseToken);
        await command.ExecuteNonQueryAsync();
    }

    public async Task FinishAsync(Guid id, string status, string? chargeId)
    {
        await using var command = db.CreateCommand(
            "UPDATE bookings SET status = @status, charge_id = @charge WHERE id = @id AND status = 'pending'");
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("status", status);
        command.Parameters.Add(new NpgsqlParameter("charge", NpgsqlDbType.Text)
        {
            Value = chargeId is null ? DBNull.Value : chargeId,
        });
        await command.ExecuteNonQueryAsync();
    }

    public async Task StartNewChargeAttemptAsync(Guid id, int failedAttempt)
    {
        await using var command = db.CreateCommand("""
            UPDATE bookings SET charge_attempt = charge_attempt + 1
            WHERE id = @id AND charge_attempt = @attempt AND status = 'pending'
            """);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("attempt", failedAttempt);
        await command.ExecuteNonQueryAsync();
    }

    public async Task<List<Guid>> FindAbandonedAsync(CancellationToken ct)
    {
        await using var command = db.CreateCommand("""
            SELECT id FROM bookings
            WHERE status = 'pending' AND next_reconcile_at <= now()
              AND (lease_until IS NULL OR lease_until < now())
            ORDER BY next_reconcile_at LIMIT 20
            """);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var ids = new List<Guid>();
        while (await reader.ReadAsync(ct))
            ids.Add(reader.GetGuid(0));
        return ids;
    }

    private static async Task<Booking?> ReadBookingAsync(NpgsqlCommand command, CancellationToken ct)
    {
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
            return null;
        return new Booking(
            reader.GetGuid(0),
            reader.IsDBNull(1) ? null : reader.GetGuid(1),
            reader.GetString(2),
            reader.GetInt64(3),
            reader.GetString(4),
            reader.GetInt32(5));
    }
}
