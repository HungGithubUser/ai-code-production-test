using Npgsql;

namespace BookingService;

public static class BookingStatus
{
    /// <summary>Holds a seat; the payment outcome is not yet known.</summary>
    public const string Pending = "pending";
    public const string Confirmed = "confirmed";
    public const string Declined = "declined";
    public const string SoldOut = "sold_out";
}

public sealed record Booking(
    Guid Id, Guid EventId, string CustomerId, long AmountCents, string Status, int Attempt);

public sealed record EventDetails(
    Guid Id, string Name, int Capacity, long PriceCents, long SeatsBooked);

public enum ReserveOutcome
{
    /// <summary>A pending booking was created and the caller holds its lease.</summary>
    Reserved,
    SoldOut,
    EventNotFound,
    /// <summary>Another request stored this idempotency key first.</summary>
    KeyTaken,
    /// <summary>All remaining seats are held by payments still in progress.</summary>
    SeatsHeld
}

public sealed class BookingStore(NpgsqlDataSource db)
{
    // Longer than the slowest settlement (four provider calls, 10 s timeout each).
    private const string LeaseDuration = "interval '60 seconds'";
    private const string RetryDelay = "interval '30 seconds'";

    private const string BookingColumns =
        "id, event_id, customer_id, amount_cents, status, attempt";

    public async Task CreateSchemaAsync()
    {
        await using var connection = await db.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();

        // The advisory lock stops two instances that start together from racing on the DDL.
        await using var command = new NpgsqlCommand("""
            SELECT pg_advisory_xact_lock(727100001);

            CREATE TABLE IF NOT EXISTS events (
                id          uuid    PRIMARY KEY,
                name        text    NOT NULL,
                capacity    integer NOT NULL CHECK (capacity >= 0),
                price_cents bigint  NOT NULL CHECK (price_cents > 0)
            );

            CREATE TABLE IF NOT EXISTS bookings (
                id              uuid        PRIMARY KEY,
                idempotency_key text        NOT NULL UNIQUE,
                event_id        uuid        NOT NULL REFERENCES events (id),
                customer_id     text        NOT NULL,
                amount_cents    bigint      NOT NULL,
                status          text        NOT NULL
                    CHECK (status IN ('pending', 'confirmed', 'declined', 'sold_out')),
                attempt         integer     NOT NULL DEFAULT 1,
                charge_id       text,
                lease_token     uuid,
                lease_until     timestamptz,
                next_retry_at   timestamptz NOT NULL,
                created_at      timestamptz NOT NULL DEFAULT now()
            );

            CREATE INDEX IF NOT EXISTS bookings_event_status
                ON bookings (event_id, status);
            CREATE INDEX IF NOT EXISTS bookings_pending
                ON bookings (next_retry_at) WHERE status = 'pending';
            """, connection, transaction);
        await command.ExecuteNonQueryAsync();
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

    public async Task<EventDetails?> FindEventAsync(Guid id)
    {
        await using var command = db.CreateCommand("""
            SELECT name, capacity, price_cents,
                   (SELECT count(*) FROM bookings b WHERE b.event_id = e.id AND b.status = 'confirmed')
            FROM events e
            WHERE id = @id
            """);
        command.Parameters.AddWithValue("id", id);
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync()
            ? new EventDetails(id, reader.GetString(0), reader.GetInt32(1), reader.GetInt64(2), reader.GetInt64(3))
            : null;
    }

    public async Task<Booking?> FindByKeyAsync(string idempotencyKey)
    {
        await using var command = db.CreateCommand(
            $"SELECT {BookingColumns} FROM bookings WHERE idempotency_key = @key");
        command.Parameters.AddWithValue("key", idempotencyKey);
        return await ReadBookingAsync(command);
    }

    public async Task<Booking?> FindByIdAsync(Guid id)
    {
        await using var command = db.CreateCommand(
            $"SELECT {BookingColumns} FROM bookings WHERE id = @id");
        command.Parameters.AddWithValue("id", id);
        return await ReadBookingAsync(command);
    }

    /// <summary>
    /// Takes a seat before any money moves, so that a customer is never charged without one.
    /// The lock on the event row serialises reservations for that event across instances.
    /// </summary>
    public async Task<(ReserveOutcome Outcome, Booking? Booking)> ReserveAsync(
        string idempotencyKey, Guid eventId, string customerId, Guid leaseToken)
    {
        await using var connection = await db.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();

        int capacity;
        long price;
        await using (var command = new NpgsqlCommand(
            "SELECT capacity, price_cents FROM events WHERE id = @id FOR NO KEY UPDATE",
            connection, transaction))
        {
            command.Parameters.AddWithValue("id", eventId);
            await using var reader = await command.ExecuteReaderAsync();
            if (!await reader.ReadAsync())
                return (ReserveOutcome.EventNotFound, null);
            capacity = reader.GetInt32(0);
            price = reader.GetInt64(1);
        }

        long confirmed;
        long pending;
        await using (var command = new NpgsqlCommand("""
            SELECT count(*) FILTER (WHERE status = 'confirmed'),
                   count(*) FILTER (WHERE status = 'pending')
            FROM bookings
            WHERE event_id = @id
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("id", eventId);
            await using var reader = await command.ExecuteReaderAsync();
            await reader.ReadAsync();
            confirmed = reader.GetInt64(0);
            pending = reader.GetInt64(1);
        }

        // A held seat may still be freed by a decline, so only confirmed seats make a final "sold out".
        var soldOut = confirmed >= capacity;
        if (!soldOut && confirmed + pending >= capacity)
            return (ReserveOutcome.SeatsHeld, null);

        var booking = new Booking(
            Guid.NewGuid(), eventId, customerId, price,
            soldOut ? BookingStatus.SoldOut : BookingStatus.Pending, 1);

        await using (var command = new NpgsqlCommand($"""
            INSERT INTO bookings (id, idempotency_key, event_id, customer_id, amount_cents, status,
                                  lease_token, lease_until, next_retry_at)
            VALUES (@id, @key, @eventId, @customerId, @amount, @status,
                    @token, now() + {LeaseDuration}, now() + {RetryDelay})
            ON CONFLICT (idempotency_key) DO NOTHING
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("id", booking.Id);
            command.Parameters.AddWithValue("key", idempotencyKey);
            command.Parameters.AddWithValue("eventId", eventId);
            command.Parameters.AddWithValue("customerId", customerId);
            command.Parameters.AddWithValue("amount", price);
            command.Parameters.AddWithValue("status", booking.Status);
            command.Parameters.AddWithValue("token", leaseToken);
            if (await command.ExecuteNonQueryAsync() == 0)
                return (ReserveOutcome.KeyTaken, null);
        }

        await transaction.CommitAsync();
        return (soldOut ? ReserveOutcome.SoldOut : ReserveOutcome.Reserved, booking);
    }

    /// <summary>
    /// Gives one worker, on either instance, the right to settle a pending booking.
    /// Returns the current row, or null when it is leased or no longer pending.
    /// </summary>
    public async Task<Booking?> TryAcquireAsync(Guid id, Guid leaseToken)
    {
        await using var command = db.CreateCommand($"""
            UPDATE bookings
            SET lease_token = @token, lease_until = now() + {LeaseDuration}
            WHERE id = @id AND status = 'pending' AND (lease_until IS NULL OR lease_until < now())
            RETURNING {BookingColumns}
            """);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("token", leaseToken);
        return await ReadBookingAsync(command);
    }

    public async Task ReleaseAsync(Guid id, Guid leaseToken)
    {
        await using var command = db.CreateCommand($"""
            UPDATE bookings
            SET lease_token = NULL, lease_until = NULL, next_retry_at = now() + {RetryDelay}
            WHERE id = @id AND lease_token = @token
            """);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("token", leaseToken);
        await command.ExecuteNonQueryAsync();
    }

    public async Task ConfirmAsync(Guid id, string chargeId)
    {
        await using var command = db.CreateCommand(
            "UPDATE bookings SET status = 'confirmed', charge_id = @chargeId WHERE id = @id AND status = 'pending'");
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("chargeId", chargeId);
        await command.ExecuteNonQueryAsync();
    }

    public async Task DeclineAsync(Guid id)
    {
        await using var command = db.CreateCommand(
            "UPDATE bookings SET status = 'declined' WHERE id = @id AND status = 'pending'");
        command.Parameters.AddWithValue("id", id);
        await command.ExecuteNonQueryAsync();
    }

    public async Task NextAttemptAsync(Guid id, Guid leaseToken)
    {
        await using var command = db.CreateCommand(
            "UPDATE bookings SET attempt = attempt + 1 WHERE id = @id AND lease_token = @token AND status = 'pending'");
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("token", leaseToken);
        await command.ExecuteNonQueryAsync();
    }

    public async Task<List<Guid>> FindStalePendingAsync(int limit, CancellationToken cancellationToken)
    {
        await using var command = db.CreateCommand("""
            SELECT id FROM bookings
            WHERE status = 'pending' AND next_retry_at <= now()
              AND (lease_until IS NULL OR lease_until < now())
            ORDER BY next_retry_at
            LIMIT @limit
            """);
        command.Parameters.AddWithValue("limit", limit);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var ids = new List<Guid>();
        while (await reader.ReadAsync(cancellationToken))
            ids.Add(reader.GetGuid(0));
        return ids;
    }

    private static async Task<Booking?> ReadBookingAsync(NpgsqlCommand command)
    {
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync()
            ? new Booking(
                reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2),
                reader.GetInt64(3), reader.GetString(4), reader.GetInt32(5))
            : null;
    }
}
