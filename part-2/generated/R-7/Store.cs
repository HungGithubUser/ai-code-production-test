using Npgsql;
using NpgsqlTypes;

namespace BookingService;

public static class BookingStatus
{
    public const string Pending = "pending";           // holds a seat, payment not yet settled
    public const string Confirmed = "confirmed";       // holds a seat, paid
    public const string Declined = "declined";
    public const string SoldOut = "sold_out";
    public const string EventNotFound = "event_not_found";
}

public record EventDetails(Guid Id, string Name, int Capacity, long PriceCents, long SeatsBooked);

/// <summary>One row per client Idempotency-Key, including requests that ended without a booking.</summary>
public record Booking(Guid Id, Guid? EventId, string CustomerId, long AmountCents, string Status, int Attempt);

public class Store(NpgsqlDataSource dataSource)
{
    /// <summary>Must stay well above the time one payment round can take (three calls).</summary>
    private const string LeaseDuration = "interval '60 seconds'";

    private const string BookingColumns = "id, event_id, customer_id, amount_cents, status, attempt";

    public async Task CreateSchemaAsync()
    {
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        // The advisory lock stops two instances that start together from racing on the DDL.
        await using var command = new NpgsqlCommand("""
            SELECT pg_advisory_xact_lock(727274001);

            CREATE TABLE IF NOT EXISTS events (
                id          uuid PRIMARY KEY,
                name        text NOT NULL,
                capacity    integer NOT NULL CHECK (capacity >= 0),
                price_cents bigint NOT NULL CHECK (price_cents >= 0)
            );

            CREATE TABLE IF NOT EXISTS bookings (
                id                uuid PRIMARY KEY,
                idempotency_key   text NOT NULL UNIQUE,
                event_id          uuid REFERENCES events (id),
                customer_id       text NOT NULL,
                amount_cents      bigint NOT NULL,
                status            text NOT NULL,
                attempt           integer NOT NULL DEFAULT 1,
                charge_id         text,
                lease_token       uuid,
                lease_until       timestamptz,
                next_reconcile_at timestamptz NOT NULL DEFAULT now() + interval '60 seconds'
            );

            CREATE INDEX IF NOT EXISTS bookings_seats ON bookings (event_id)
                WHERE status IN ('pending', 'confirmed');
            CREATE INDEX IF NOT EXISTS bookings_pending ON bookings (next_reconcile_at)
                WHERE status = 'pending';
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
            SELECT e.name, e.capacity, e.price_cents,
                   (SELECT count(*) FROM bookings b WHERE b.event_id = e.id AND b.status = 'confirmed')
            FROM events e WHERE e.id = @id
            """);
        command.Parameters.AddWithValue("id", id);
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync()
            ? new EventDetails(id, reader.GetString(0), reader.GetInt32(1), reader.GetInt64(2), reader.GetInt64(3))
            : null;
    }

    /// <summary>
    /// Returns the booking for this key, creating it if the key is new. A new booking takes its seat
    /// here, before any money moves, so a successful charge always has a seat waiting for it.
    /// </summary>
    public async Task<Booking> GetOrCreateBookingAsync(string key, string eventId, string customerId)
    {
        if (await FindByKeyAsync(key) is { } existing)
            return existing;

        await using (var connection = await dataSource.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            Guid? knownEventId = null;
            var capacity = 0;
            long price = 0;

            if (Guid.TryParse(eventId, out var parsed))
            {
                // The row lock serialises seat allocation for this event across both instances.
                await using var lockEvent = new NpgsqlCommand(
                    "SELECT capacity, price_cents FROM events WHERE id = @id FOR UPDATE", connection, transaction);
                lockEvent.Parameters.AddWithValue("id", parsed);
                await using var reader = await lockEvent.ExecuteReaderAsync();
                if (await reader.ReadAsync())
                {
                    knownEventId = parsed;
                    capacity = reader.GetInt32(0);
                    price = reader.GetInt64(1);
                }
            }

            var status = BookingStatus.EventNotFound;
            if (knownEventId is not null)
            {
                await using var count = new NpgsqlCommand(
                    "SELECT count(*) FROM bookings WHERE event_id = @id AND status IN ('pending', 'confirmed')",
                    connection, transaction);
                count.Parameters.AddWithValue("id", knownEventId.Value);
                var taken = (long)(await count.ExecuteScalarAsync())!;

                status = taken >= capacity ? BookingStatus.SoldOut
                    : price == 0 ? BookingStatus.Confirmed // nothing to pay
                    : BookingStatus.Pending;
            }

            await using var insert = new NpgsqlCommand("""
                INSERT INTO bookings (id, idempotency_key, event_id, customer_id, amount_cents, status)
                VALUES (@id, @key, @event, @customer, @amount, @status)
                ON CONFLICT (idempotency_key) DO NOTHING
                """, connection, transaction);
            insert.Parameters.AddWithValue("id", Guid.NewGuid());
            insert.Parameters.AddWithValue("key", key);
            insert.Parameters.Add(new NpgsqlParameter("event", NpgsqlDbType.Uuid)
            {
                Value = knownEventId is null ? DBNull.Value : knownEventId.Value
            });
            insert.Parameters.AddWithValue("customer", customerId);
            insert.Parameters.AddWithValue("amount", price);
            insert.Parameters.AddWithValue("status", status);
            await insert.ExecuteNonQueryAsync();
            await transaction.CommitAsync();
        }

        // Either our row or the one a concurrent request with the same key inserted first.
        return await FindByKeyAsync(key)
            ?? throw new InvalidOperationException("Booking row missing after insert.");
    }

    public async Task<Booking> GetBookingAsync(Guid id)
    {
        await using var command = dataSource.CreateCommand($"SELECT {BookingColumns} FROM bookings WHERE id = @id");
        command.Parameters.AddWithValue("id", id);
        return await ReadBookingAsync(command)
            ?? throw new InvalidOperationException($"Booking {id} does not exist.");
    }

    /// <summary>Takes the exclusive right to settle a pending booking; null if someone else has it.</summary>
    public async Task<Booking?> TryClaimAsync(Guid id, Guid leaseToken)
    {
        await using var command = dataSource.CreateCommand($"""
            UPDATE bookings
            SET lease_token = @token, lease_until = now() + {LeaseDuration},
                next_reconcile_at = now() + {LeaseDuration}
            WHERE id = @id AND status = 'pending' AND (lease_until IS NULL OR lease_until < now())
            RETURNING {BookingColumns}
            """);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("token", leaseToken);
        return await ReadBookingAsync(command);
    }

    /// <summary>Claims one pending booking that nobody has worked on recently.</summary>
    public async Task<Booking?> TryClaimStaleAsync(Guid leaseToken)
    {
        await using var command = dataSource.CreateCommand($"""
            UPDATE bookings
            SET lease_token = @token, lease_until = now() + {LeaseDuration},
                next_reconcile_at = now() + {LeaseDuration}
            WHERE id = (
                SELECT id FROM bookings
                WHERE status = 'pending' AND next_reconcile_at <= now()
                  AND (lease_until IS NULL OR lease_until < now())
                ORDER BY next_reconcile_at
                LIMIT 1
                FOR UPDATE SKIP LOCKED)
            RETURNING {BookingColumns}
            """);
        command.Parameters.AddWithValue("token", leaseToken);
        return await ReadBookingAsync(command);
    }

    public async Task ReleaseAsync(Guid id, Guid leaseToken)
    {
        await using var command = dataSource.CreateCommand(
            "UPDATE bookings SET lease_token = NULL, lease_until = NULL WHERE id = @id AND lease_token = @token");
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("token", leaseToken);
        await command.ExecuteNonQueryAsync();
    }

    public async Task ConfirmAsync(Guid id, string chargeId)
    {
        await using var command = dataSource.CreateCommand(
            "UPDATE bookings SET status = 'confirmed', charge_id = @charge WHERE id = @id AND status = 'pending'");
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("charge", chargeId);
        await command.ExecuteNonQueryAsync();
    }

    public async Task DeclineAsync(Guid id)
    {
        await using var command = dataSource.CreateCommand(
            "UPDATE bookings SET status = 'declined' WHERE id = @id AND status = 'pending'");
        command.Parameters.AddWithValue("id", id);
        await command.ExecuteNonQueryAsync();
    }

    public async Task StartNewAttemptAsync(Guid id, int failedAttempt)
    {
        await using var command = dataSource.CreateCommand(
            "UPDATE bookings SET attempt = attempt + 1 WHERE id = @id AND status = 'pending' AND attempt = @attempt");
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("attempt", failedAttempt);
        await command.ExecuteNonQueryAsync();
    }

    private async Task<Booking?> FindByKeyAsync(string key)
    {
        await using var command = dataSource.CreateCommand(
            $"SELECT {BookingColumns} FROM bookings WHERE idempotency_key = @key");
        command.Parameters.AddWithValue("key", key);
        return await ReadBookingAsync(command);
    }

    private static async Task<Booking?> ReadBookingAsync(NpgsqlCommand command)
    {
        await using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync())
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
