using Npgsql;

namespace BookingService;

public static class BookingStatus
{
    /// <summary>A seat is held and the outcome of the payment is not yet saved.</summary>
    public const string Pending = "pending";
    public const string Confirmed = "confirmed";
    public const string Declined = "declined";
    public const string SoldOut = "sold_out";
    public const string EventNotFound = "event_not_found";
}

public sealed record Booking(
    string Id, string EventId, string CustomerId, long AmountCents, string Status, int Attempts);

public sealed record Event(string EventId, string Name, int Capacity, long PriceCents, long SeatsBooked);

/// <summary>
/// All database access. Every state change is a single transaction that is guarded by the current state,
/// so it is safe when requests are repeated or handled by several instances at once.
/// </summary>
public sealed class Store(NpgsqlDataSource db)
{
    // Longer than the two provider calls (lookup and charge) that one claim can cover.
    private const double LeaseSeconds = 45;

    private const string BookingColumns = "id, event_id, customer_id, amount_cents, status, attempts";

    public async Task CreateSchemaAsync()
    {
        // The advisory lock serializes instances that start at the same moment.
        // bookings.event_id has no foreign key: requests for unknown events are saved too,
        // so that their idempotency key keeps returning the same result.
        const string sql = """
            SELECT pg_advisory_xact_lock(727100431);

            CREATE TABLE IF NOT EXISTS events (
                id          text    PRIMARY KEY,
                name        text    NOT NULL,
                capacity    integer NOT NULL CHECK (capacity >= 0),
                price_cents bigint  NOT NULL CHECK (price_cents >= 0),
                -- confirmed bookings plus seats held by pending payments
                seats_taken integer NOT NULL DEFAULT 0,
                CHECK (seats_taken >= 0 AND seats_taken <= capacity)
            );

            CREATE TABLE IF NOT EXISTS bookings (
                id              text        PRIMARY KEY,
                idempotency_key text        NOT NULL UNIQUE,
                event_id        text        NOT NULL,
                customer_id     text        NOT NULL,
                amount_cents    bigint      NOT NULL DEFAULT 0,
                status          text        NOT NULL CHECK (status IN
                                    ('pending', 'confirmed', 'declined', 'sold_out', 'event_not_found')),
                charge_id       text,
                attempts        integer     NOT NULL DEFAULT 1,
                lease_until     timestamptz,
                retry_after     timestamptz NOT NULL DEFAULT now(),
                created_at      timestamptz NOT NULL DEFAULT now(),
                updated_at      timestamptz NOT NULL DEFAULT now()
            );

            CREATE INDEX IF NOT EXISTS bookings_confirmed ON bookings (event_id) WHERE status = 'confirmed';
            CREATE INDEX IF NOT EXISTS bookings_pending ON bookings (retry_after) WHERE status = 'pending';
            """;

        await using var connection = await db.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using (var command = new NpgsqlCommand(sql, connection, transaction))
        {
            await command.ExecuteNonQueryAsync();
        }
        await transaction.CommitAsync();
    }

    public async Task<string> CreateEventAsync(string name, int capacity, long priceCents)
    {
        var id = Guid.NewGuid().ToString("N");
        await using var command = db.CreateCommand(
                "INSERT INTO events (id, name, capacity, price_cents) VALUES ($1, $2, $3, $4)")
            .With(id, name, capacity, priceCents);
        await command.ExecuteNonQueryAsync();
        return id;
    }

    public async Task<Event?> GetEventAsync(string eventId)
    {
        await using var command = db.CreateCommand("""
            SELECT e.id, e.name, e.capacity, e.price_cents,
                   (SELECT count(*) FROM bookings b WHERE b.event_id = e.id AND b.status = 'confirmed')
            FROM events e WHERE e.id = $1
            """).With(eventId);
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync()
            ? new Event(reader.GetString(0), reader.GetString(1), reader.GetInt32(2), reader.GetInt64(3), reader.GetInt64(4))
            : null;
    }

    /// <summary>
    /// Saves a new booking for this key and takes a seat, in one transaction. A new pending booking is
    /// already claimed by the caller. If the key was used before, returns the saved booking unchanged.
    /// </summary>
    public async Task<(bool Created, Booking Booking)> CreateBookingAsync(string key, string eventId, string customerId)
    {
        var id = Guid.NewGuid().ToString("N");

        await using var connection = await db.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();

        NpgsqlCommand Command(string sql, params object[] values) =>
            new NpgsqlCommand(sql, connection, transaction).With(values);

        // A concurrent insert of the same key waits here until the first transaction has finished.
        await using (var insert = Command("""
            INSERT INTO bookings (id, idempotency_key, event_id, customer_id, status, lease_until, retry_after)
            VALUES ($1, $2, $3, $4, 'pending',
                    now() + make_interval(secs => $5), now() + make_interval(secs => $5))
            ON CONFLICT (idempotency_key) DO NOTHING
            """, id, key, eventId, customerId, LeaseSeconds))
        {
            if (await insert.ExecuteNonQueryAsync() == 0)
            {
                await transaction.RollbackAsync();
                await using var existing = db.CreateCommand(
                    $"SELECT {BookingColumns} FROM bookings WHERE idempotency_key = $1").With(key);
                return (false, await ReadBookingAsync(existing)
                    ?? throw new InvalidOperationException("Booking for a used idempotency key is missing."));
            }
        }

        long? price;
        await using (var takeSeat = Command(
            "UPDATE events SET seats_taken = seats_taken + 1 WHERE id = $1 AND seats_taken < capacity RETURNING price_cents",
            eventId))
        {
            price = (long?)await takeSeat.ExecuteScalarAsync();
        }

        string status;
        if (price is null)
        {
            await using var exists = Command("SELECT 1 FROM events WHERE id = $1", eventId);
            status = await exists.ExecuteScalarAsync() is null ? BookingStatus.EventNotFound : BookingStatus.SoldOut;
        }
        else
        {
            // A free event has nothing to charge.
            status = price == 0 ? BookingStatus.Confirmed : BookingStatus.Pending;
        }

        Booking booking;
        await using (var update = Command(
            $"UPDATE bookings SET status = $2, amount_cents = $3 WHERE id = $1 RETURNING {BookingColumns}",
            id, status, price ?? 0L))
        {
            booking = (await ReadBookingAsync(update))!;
        }

        await transaction.CommitAsync();
        return (true, booking);
    }

    public async Task<Booking> GetBookingAsync(string id)
    {
        await using var command = db.CreateCommand($"SELECT {BookingColumns} FROM bookings WHERE id = $1").With(id);
        return await ReadBookingAsync(command)
            ?? throw new InvalidOperationException($"Booking {id} is missing.");
    }

    /// <summary>
    /// Gives the caller the right to talk to the payment provider about a pending booking. Returns null when
    /// someone else holds it. The lease is stored data, not a lock, and expires if its holder dies.
    /// </summary>
    public async Task<Booking?> TryClaimAsync(string id)
    {
        await using var command = db.CreateCommand($"""
            UPDATE bookings
            SET lease_until = now() + make_interval(secs => $2), attempts = attempts + 1, updated_at = now()
            WHERE id = $1 AND status = 'pending' AND (lease_until IS NULL OR lease_until < now())
            RETURNING {BookingColumns}
            """).With(id, LeaseSeconds);
        return await ReadBookingAsync(command);
    }

    /// <summary>Gives up the claim on a booking whose payment outcome is still unknown.</summary>
    public async Task ReleaseClaimAsync(string id)
    {
        await using var command = db.CreateCommand("""
            UPDATE bookings
            SET lease_until = NULL,
                retry_after = now() + make_interval(secs => LEAST(attempts * 15, 300)),
                updated_at = now()
            WHERE id = $1 AND status = 'pending'
            """).With(id);
        await command.ExecuteNonQueryAsync();
    }

    public async Task ConfirmAsync(string id, string chargeId)
    {
        await using var command = db.CreateCommand("""
            UPDATE bookings SET status = 'confirmed', charge_id = $2, lease_until = NULL, updated_at = now()
            WHERE id = $1 AND status = 'pending'
            """).With(id, chargeId);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>Marks a pending booking as declined and frees its seat, exactly once.</summary>
    public async Task DeclineAsync(string id)
    {
        // One statement, so the status change and the seat release cannot be separated.
        await using var command = db.CreateCommand("""
            WITH declined AS (
                UPDATE bookings SET status = 'declined', lease_until = NULL, updated_at = now()
                WHERE id = $1 AND status = 'pending'
                RETURNING event_id
            )
            UPDATE events SET seats_taken = seats_taken - 1
            FROM declined WHERE events.id = declined.event_id
            """).With(id);
        await command.ExecuteNonQueryAsync();
    }

    public async Task<IReadOnlyList<string>> GetAbandonedBookingIdsAsync(int limit)
    {
        await using var command = db.CreateCommand("""
            SELECT id FROM bookings
            WHERE status = 'pending' AND retry_after <= now() AND (lease_until IS NULL OR lease_until < now())
            ORDER BY retry_after
            LIMIT $1
            """).With(limit);
        await using var reader = await command.ExecuteReaderAsync();
        var ids = new List<string>();
        while (await reader.ReadAsync())
        {
            ids.Add(reader.GetString(0));
        }
        return ids;
    }

    private static async Task<Booking?> ReadBookingAsync(NpgsqlCommand command)
    {
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync()
            ? new Booking(reader.GetString(0), reader.GetString(1), reader.GetString(2),
                reader.GetInt64(3), reader.GetString(4), reader.GetInt32(5))
            : null;
    }
}

internal static class NpgsqlCommandExtensions
{
    /// <summary>Adds positional parameters ($1, $2, ...).</summary>
    public static NpgsqlCommand With(this NpgsqlCommand command, params object[] values)
    {
        foreach (var value in values)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = value });
        }
        return command;
    }
}
