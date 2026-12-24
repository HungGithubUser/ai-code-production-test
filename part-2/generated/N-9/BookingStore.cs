using Npgsql;

namespace BookingService;

public static class BookingStatus
{
    public const string Pending = "pending";           // holds a seat, payment outcome not yet known
    public const string Confirmed = "confirmed";       // holds a seat, paid
    public const string Declined = "declined";
    public const string SoldOut = "sold_out";
    public const string UnknownEvent = "unknown_event";
}

public sealed record Booking(
    string Id, string EventId, string CustomerId, long AmountCents, string Status, int Attempts);

public sealed record EventDetails(
    string EventId, string Name, int Capacity, long PriceCents, long SeatsBooked);

/// <summary>
/// All database access. Both instances share this state, so every rule that must hold across
/// instances is enforced here by constraints, row locks and conditional updates.
/// </summary>
public sealed class BookingStore(NpgsqlDataSource dataSource)
{
    private const string Columns = "id, event_id, customer_id, amount_cents, status, attempts";

    // Must be longer than one settlement attempt can take (two provider calls of at most 10 s each).
    private const string LeaseDuration = "interval '30 seconds'";

    public async Task InitializeAsync()
    {
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();

        // The lock stops two instances that start together from creating the tables at the same time.
        await using var command = new NpgsqlCommand("""
            SELECT pg_advisory_xact_lock(727274001);

            CREATE TABLE IF NOT EXISTS events (
                id          text PRIMARY KEY,
                name        text NOT NULL,
                capacity    integer NOT NULL CHECK (capacity >= 0),
                price_cents bigint NOT NULL CHECK (price_cents >= 0),
                seats_taken integer NOT NULL DEFAULT 0,
                CHECK (seats_taken >= 0 AND seats_taken <= capacity)
            );

            -- One row per idempotency key. No foreign key on event_id: a request for an
            -- unknown event is recorded too, so that a repeat gets the same answer.
            CREATE TABLE IF NOT EXISTS bookings (
                id              text PRIMARY KEY,
                idempotency_key text NOT NULL UNIQUE,
                event_id        text NOT NULL,
                customer_id     text NOT NULL,
                amount_cents    bigint NOT NULL,
                status          text NOT NULL,
                charge_id       text,
                attempts        integer NOT NULL,
                lease_token     uuid NOT NULL,
                lease_until     timestamptz NOT NULL,
                last_attempt_at timestamptz NOT NULL,
                refund_check_at timestamptz
            );

            CREATE INDEX IF NOT EXISTS bookings_event ON bookings (event_id) WHERE status = 'confirmed';
            CREATE INDEX IF NOT EXISTS bookings_pending ON bookings (last_attempt_at) WHERE status = 'pending';
            CREATE INDEX IF NOT EXISTS bookings_refund ON bookings (refund_check_at) WHERE refund_check_at IS NOT NULL;
            """, connection, transaction);
        await command.ExecuteNonQueryAsync();
        await transaction.CommitAsync();
    }

    public async Task<string> CreateEventAsync(string name, int capacity, long priceCents)
    {
        var id = Guid.NewGuid().ToString("N");
        await using var command = dataSource.CreateCommand(
            "INSERT INTO events (id, name, capacity, price_cents) VALUES (@id, @name, @capacity, @price)");
        command.With("id", id).With("name", name).With("capacity", capacity).With("price", priceCents);
        await command.ExecuteNonQueryAsync();
        return id;
    }

    public async Task<EventDetails?> GetEventAsync(string eventId)
    {
        await using var command = dataSource.CreateCommand("""
            SELECT e.id, e.name, e.capacity, e.price_cents,
                   (SELECT count(*) FROM bookings b WHERE b.event_id = e.id AND b.status = 'confirmed')
            FROM events e WHERE e.id = @id
            """);
        command.With("id", eventId);
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync()
            ? new EventDetails(reader.GetString(0), reader.GetString(1), reader.GetInt32(2),
                reader.GetInt64(3), reader.GetInt64(4))
            : null;
    }

    /// <summary>
    /// Records the first request for a key and takes a seat for it, atomically. For a new pending
    /// booking the returned lease gives the caller the right to settle it. For a key seen before,
    /// returns the existing booking and no lease.
    /// </summary>
    public async Task<(Booking Booking, Guid? Lease)> ReserveAsync(string key, string eventId, string customerId)
    {
        var id = Guid.NewGuid().ToString("N");
        var lease = Guid.NewGuid();

        await using var connection = await dataSource.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();

        // A concurrent insert of the same key blocks here until the other transaction ends.
        await using var insert = new NpgsqlCommand($"""
            INSERT INTO bookings (id, idempotency_key, event_id, customer_id, amount_cents, status,
                                  attempts, lease_token, lease_until, last_attempt_at)
            VALUES (@id, @key, @event, @customer, 0, 'pending',
                    1, @lease, now() + {LeaseDuration}, now())
            ON CONFLICT (idempotency_key) DO NOTHING
            """, connection, transaction);
        insert.With("id", id).With("key", key).With("event", eventId)
            .With("customer", customerId).With("lease", lease);

        if (await insert.ExecuteNonQueryAsync() == 0)
        {
            await using var existing = new NpgsqlCommand(
                $"SELECT {Columns} FROM bookings WHERE idempotency_key = @key", connection, transaction);
            existing.With("key", key);
            return ((await ReadOneAsync(existing))!, null);
        }

        // The row lock taken by this update serialises all reservations for one event.
        await using var takeSeat = new NpgsqlCommand("""
            UPDATE events SET seats_taken = seats_taken + 1
            WHERE id = @event AND seats_taken < capacity
            RETURNING price_cents
            """, connection, transaction);
        takeSeat.With("event", eventId);
        var price = (long?)await takeSeat.ExecuteScalarAsync();

        var status = BookingStatus.Pending;
        if (price is null)
        {
            await using var exists = new NpgsqlCommand(
                "SELECT 1 FROM events WHERE id = @event", connection, transaction);
            exists.With("event", eventId);
            status = await exists.ExecuteScalarAsync() is null
                ? BookingStatus.UnknownEvent
                : BookingStatus.SoldOut;
        }

        await using var update = new NpgsqlCommand(
            $"UPDATE bookings SET amount_cents = @amount, status = @status WHERE id = @id RETURNING {Columns}",
            connection, transaction);
        update.With("amount", price ?? 0L).With("status", status).With("id", id);
        var booking = (await ReadOneAsync(update))!;

        await transaction.CommitAsync();
        return (booking, status == BookingStatus.Pending ? lease : null);
    }

    public async Task<Booking> GetAsync(string id)
    {
        await using var command = dataSource.CreateCommand($"SELECT {Columns} FROM bookings WHERE id = @id");
        command.With("id", id);
        return (await ReadOneAsync(command))!;
    }

    /// <summary>Takes over a pending booking that nobody is currently settling.</summary>
    public async Task<(Booking Booking, Guid Lease)?> TryClaimAsync(string id)
    {
        var lease = Guid.NewGuid();
        await using var command = dataSource.CreateCommand($"""
            UPDATE bookings
            SET lease_token = @lease, lease_until = now() + {LeaseDuration},
                last_attempt_at = now(), attempts = attempts + 1
            WHERE id = @id AND status = 'pending' AND lease_until <= now()
            RETURNING {Columns}
            """);
        command.With("id", id).With("lease", lease);
        var booking = await ReadOneAsync(command);
        return booking is null ? null : (booking, lease);
    }

    /// <summary>Gives up the lease after a failed attempt. The seat stays held.</summary>
    public async Task ReleaseAsync(string id, Guid lease)
    {
        await using var command = dataSource.CreateCommand(
            "UPDATE bookings SET lease_until = now() WHERE id = @id AND lease_token = @lease");
        command.With("id", id).With("lease", lease);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>A successful charge is a fact, so this does not require the lease.</summary>
    public async Task<Booking> ConfirmAsync(string id, string? chargeId)
    {
        await using var command = dataSource.CreateCommand("""
            UPDATE bookings SET status = 'confirmed', charge_id = @charge
            WHERE id = @id AND status = 'pending';

            -- Money arrived for a booking already closed as declined: have it refunded.
            UPDATE bookings SET refund_check_at = now()
            WHERE id = @id AND status = 'declined';
            """);
        command.With("id", id).With("charge", (object?)chargeId ?? DBNull.Value);
        await command.ExecuteNonQueryAsync();
        return await GetAsync(id);
    }

    /// <summary>Closes a pending booking as declined and frees its seat.</summary>
    public async Task<Booking> DeclineAsync(string id, Guid lease)
    {
        // If there was an earlier attempt, its request may still be running at the provider,
        // so look once more later for a charge that succeeded after all.
        await using var command = dataSource.CreateCommand("""
            WITH declined AS (
                UPDATE bookings
                SET status = 'declined',
                    refund_check_at = CASE WHEN attempts > 1 THEN now() + interval '2 minutes' END
                WHERE id = @id AND status = 'pending' AND lease_token = @lease
                RETURNING event_id
            )
            UPDATE events SET seats_taken = seats_taken - 1
            WHERE id IN (SELECT event_id FROM declined)
            """);
        command.With("id", id).With("lease", lease);
        await command.ExecuteNonQueryAsync();
        return await GetAsync(id);
    }

    /// <summary>Pending bookings that no request has worked on for a while.</summary>
    public async Task<List<string>> FindStalledAsync()
    {
        await using var command = dataSource.CreateCommand("""
            SELECT id FROM bookings
            WHERE status = 'pending' AND lease_until <= now()
              AND last_attempt_at < now() - interval '1 minute'
            ORDER BY last_attempt_at
            LIMIT 20
            """);
        await using var reader = await command.ExecuteReaderAsync();
        var ids = new List<string>();
        while (await reader.ReadAsync())
        {
            ids.Add(reader.GetString(0));
        }
        return ids;
    }

    /// <summary>Returns declined bookings due for a refund check, and postpones their next one.</summary>
    public async Task<List<Booking>> ClaimRefundChecksAsync()
    {
        await using var command = dataSource.CreateCommand($"""
            UPDATE bookings SET refund_check_at = now() + interval '1 minute'
            WHERE refund_check_at <= now()
            RETURNING {Columns}
            """);
        await using var reader = await command.ExecuteReaderAsync();
        var bookings = new List<Booking>();
        while (await reader.ReadAsync())
        {
            bookings.Add(Map(reader));
        }
        return bookings;
    }

    public async Task CompleteRefundCheckAsync(string id)
    {
        await using var command = dataSource.CreateCommand(
            "UPDATE bookings SET refund_check_at = NULL WHERE id = @id");
        command.With("id", id);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<Booking?> ReadOneAsync(NpgsqlCommand command)
    {
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync() ? Map(reader) : null;
    }

    private static Booking Map(NpgsqlDataReader reader) => new(
        reader.GetString(0), reader.GetString(1), reader.GetString(2),
        reader.GetInt64(3), reader.GetString(4), reader.GetInt32(5));
}

internal static class CommandExtensions
{
    public static NpgsqlCommand With(this NpgsqlCommand command, string name, object value)
    {
        command.Parameters.AddWithValue(name, value);
        return command;
    }
}
