using System.Data;
using Npgsql;

namespace BookingService;

public static class BookingStatus
{
    public const string Pending = "pending";     // holds a seat, payment outcome not yet known
    public const string Confirmed = "confirmed"; // holds a seat, paid
    public const string Declined = "declined";   // no seat
    public const string SoldOut = "sold_out";    // no seat
    public const string Expired = "expired";     // no seat; any charge that turns up is refunded
}

public sealed record Event(Guid Id, string Name, int Capacity, long PriceCents, long SeatsBooked);

public sealed record Booking(Guid Id, Guid EventId, string CustomerId, long AmountCents, string Status)
{
    /// <summary>Sent to the provider as both reference and idempotency key, so every retry uses the same one.</summary>
    public string PaymentReference => $"booking-{Id:N}";
}

/// <summary>A booking claimed by the recovery worker.</summary>
public sealed record DueBooking(Booking Booking, bool Abandoned, bool RecheckOver);

public sealed class Store(NpgsqlDataSource db)
{
    // Longer than the payment timeout, so a live attempt keeps its lease.
    private static readonly TimeSpan Lease = TimeSpan.FromSeconds(30);

    private const string Columns = "id, event_id, customer_id, amount_cents, status";

    public async Task InitializeAsync()
    {
        await using var connection = await db.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        // The advisory lock stops instances that start together from racing on CREATE ... IF NOT EXISTS.
        await using var command = new NpgsqlCommand(
            """
            SELECT pg_advisory_xact_lock(7246001);

            CREATE TABLE IF NOT EXISTS events (
                id          uuid    PRIMARY KEY,
                name        text    NOT NULL,
                capacity    integer NOT NULL CHECK (capacity >= 0),
                price_cents bigint  NOT NULL CHECK (price_cents >= 0),
                seats_taken integer NOT NULL DEFAULT 0,
                CHECK (seats_taken >= 0 AND seats_taken <= capacity)
            );

            CREATE TABLE IF NOT EXISTS bookings (
                id              uuid        PRIMARY KEY,
                event_id        uuid        NOT NULL REFERENCES events (id),
                idempotency_key text        NOT NULL,
                customer_id     text        NOT NULL,
                amount_cents    bigint      NOT NULL,
                status          text        NOT NULL
                    CHECK (status IN ('pending', 'confirmed', 'declined', 'sold_out', 'expired')),
                charge_id       text,
                attempts        integer     NOT NULL DEFAULT 0,
                attempted_at    timestamptz NOT NULL DEFAULT now(),
                lease_token     uuid,
                lease_until     timestamptz,
                next_check_at   timestamptz,
                settled_at      timestamptz,
                refunded_at     timestamptz,
                created_at      timestamptz NOT NULL DEFAULT now(),
                UNIQUE (event_id, idempotency_key)
            );

            CREATE INDEX IF NOT EXISTS bookings_due ON bookings (next_check_at) WHERE next_check_at IS NOT NULL;
            """, connection, transaction);
        await command.ExecuteNonQueryAsync();
        await transaction.CommitAsync();
    }

    public async Task<Guid> CreateEventAsync(string name, int capacity, long priceCents)
    {
        var id = Guid.NewGuid();
        await ExecuteAsync(
            "INSERT INTO events (id, name, capacity, price_cents) VALUES (@id, @name, @capacity, @price)",
            ("id", id), ("name", name), ("capacity", capacity), ("price", priceCents));
        return id;
    }

    public async Task<Event?> GetEventAsync(Guid id)
    {
        await using var command = Command(
            """
            SELECT e.id, e.name, e.capacity, e.price_cents,
                   (SELECT count(*) FROM bookings b WHERE b.event_id = e.id AND b.status = 'confirmed')
            FROM events e WHERE e.id = @id
            """, ("id", id));
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync()
            ? new Event(reader.GetGuid(0), reader.GetString(1), reader.GetInt32(2), reader.GetInt64(3), reader.GetInt64(4))
            : null;
    }

    /// <summary>
    /// Creates the booking for this key and takes a seat, or returns the booking that already has the key.
    /// Returns null when the event does not exist.
    /// </summary>
    public Task<Booking?> ReserveAsync(Guid eventId, string customerId, string key) => RetryAsync(async () =>
    {
        await using var connection = await db.OpenConnectionAsync();
        await using (var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted))
        {
            var id = Guid.NewGuid();

            // A concurrent insert of the same key waits here until the first one commits.
            await using var insert = new NpgsqlCommand(
                """
                INSERT INTO bookings (id, event_id, idempotency_key, customer_id, amount_cents, status, settled_at)
                SELECT @id, e.id, @key, @customer, e.price_cents, 'sold_out', now()
                FROM events e WHERE e.id = @event
                ON CONFLICT (event_id, idempotency_key) DO NOTHING
                """, connection, transaction);
            insert.Parameters.AddWithValue("id", id);
            insert.Parameters.AddWithValue("event", eventId);
            insert.Parameters.AddWithValue("key", key);
            insert.Parameters.AddWithValue("customer", customerId);

            if (await insert.ExecuteNonQueryAsync() == 1)
            {
                // The capacity rule: one atomic statement. A free event is confirmed at once.
                await using var take = new NpgsqlCommand(
                    """
                    WITH seat AS (
                        UPDATE events SET seats_taken = seats_taken + 1
                        WHERE id = @event AND seats_taken < capacity
                        RETURNING price_cents
                    )
                    UPDATE bookings SET
                        status        = CASE WHEN seat.price_cents = 0 THEN 'confirmed' ELSE 'pending' END,
                        settled_at    = CASE WHEN seat.price_cents = 0 THEN now() END,
                        next_check_at = CASE WHEN seat.price_cents = 0 THEN NULL ELSE now() + @lease END
                    FROM seat WHERE bookings.id = @id
                    """, connection, transaction);
                take.Parameters.AddWithValue("id", id);
                take.Parameters.AddWithValue("event", eventId);
                take.Parameters.AddWithValue("lease", Lease);
                await take.ExecuteNonQueryAsync();
            }

            await transaction.CommitAsync();
        }

        await using var select = new NpgsqlCommand(
            $"SELECT {Columns} FROM bookings WHERE event_id = @event AND idempotency_key = @key", connection);
        select.Parameters.AddWithValue("event", eventId);
        select.Parameters.AddWithValue("key", key);
        await using var reader = await select.ExecuteReaderAsync();
        return await reader.ReadAsync() ? Read(reader) : null;
    });

    public async Task<Booking> GetBookingAsync(Guid id)
    {
        await using var command = Command($"SELECT {Columns} FROM bookings WHERE id = @id", ("id", id));
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync() ? Read(reader) : throw new InvalidOperationException($"Booking {id} is missing");
    }

    /// <summary>Records that a charge attempt is about to start. False if someone else is working on the booking.</summary>
    public Task<bool> ClaimForChargeAsync(Guid id, Guid token) => RetryAsync(async () => await ExecuteAsync(
        """
        UPDATE bookings SET
            lease_token = @token, lease_until = now() + @lease, next_check_at = now() + @lease,
            attempts = attempts + 1, attempted_at = now()
        WHERE id = @id AND status = 'pending' AND (lease_until IS NULL OR lease_until < now())
        """, ("id", id), ("token", token), ("lease", Lease)) == 1);

    public Task ReleaseAsync(Guid id, Guid token) => ExecuteAsync(
        "UPDATE bookings SET lease_token = NULL, lease_until = NULL WHERE id = @id AND lease_token = @token",
        ("id", id), ("token", token));

    public Task ConfirmAsync(Guid id, string chargeId) => RetryAsync(async () =>
    {
        var confirmed = await ExecuteAsync(
            """
            UPDATE bookings SET status = 'confirmed', charge_id = @charge, settled_at = now(),
                next_check_at = NULL, lease_token = NULL, lease_until = NULL
            WHERE id = @id AND status = 'pending'
            """, ("id", id), ("charge", chargeId));

        if (confirmed == 0)
        {
            // Money was taken for a booking that already lost its seat: have the worker refund it now.
            await ExecuteAsync(
                "UPDATE bookings SET next_check_at = now() WHERE id = @id AND status IN ('expired', 'declined')",
                ("id", id));
        }
        return confirmed;
    });

    /// <summary>
    /// Ends a pending booking without payment and frees its seat, in one statement. An earlier attempt with an
    /// unknown outcome may still charge the customer, so the worker keeps checking in that case.
    /// </summary>
    public Task DeclineAsync(Guid id) => ReleaseSeatAsync(id, BookingStatus.Declined, alwaysRecheck: false);

    public Task ExpireAsync(Guid id) => ReleaseSeatAsync(id, BookingStatus.Expired, alwaysRecheck: true);

    private Task ReleaseSeatAsync(Guid id, string status, bool alwaysRecheck) => RetryAsync(() => ExecuteAsync(
        """
        WITH ended AS (
            UPDATE bookings SET status = @status, settled_at = now(),
                next_check_at = CASE WHEN @recheck OR attempts > 1 THEN now() + @lease END,
                lease_token = NULL, lease_until = NULL
            WHERE id = @id AND status = 'pending'
            RETURNING event_id
        )
        UPDATE events SET seats_taken = seats_taken - 1 WHERE id IN (SELECT event_id FROM ended)
        """, ("id", id), ("status", status), ("recheck", alwaysRecheck), ("lease", Lease)));

    /// <summary>Claims one booking that needs attention. SKIP LOCKED lets instances share the work.</summary>
    public Task<DueBooking?> ClaimDueAsync(Guid token, TimeSpan abandonAfter) => RetryAsync(async () =>
    {
        await using var command = Command(
            $"""
            UPDATE bookings SET
                lease_token = @token,
                lease_until = now() + @lease,
                next_check_at = now() + CASE WHEN status = 'pending' THEN @lease
                    ELSE LEAST(interval '1 hour', GREATEST(@lease, (now() - settled_at) / 2)) END
            WHERE id = (
                SELECT id FROM bookings
                WHERE next_check_at <= now() AND (lease_until IS NULL OR lease_until < now())
                ORDER BY next_check_at
                LIMIT 1
                FOR UPDATE SKIP LOCKED)
            RETURNING {Columns},
                attempted_at < now() - @abandon,
                COALESCE(settled_at < now() - interval '24 hours', false)
            """, ("token", token), ("lease", Lease), ("abandon", abandonAfter));
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync()
            ? new DueBooking(Read(reader), reader.GetBoolean(5), reader.GetBoolean(6))
            : null;
    });

    public Task RecordRefundAsync(Guid id, string chargeId) => ExecuteAsync(
        "UPDATE bookings SET charge_id = @charge, refunded_at = now() WHERE id = @id",
        ("id", id), ("charge", chargeId));

    public Task StopCheckingAsync(Guid id, Guid token) => ExecuteAsync(
        "UPDATE bookings SET next_check_at = NULL WHERE id = @id AND lease_token = @token",
        ("id", id), ("token", token));

    private static Booking Read(NpgsqlDataReader reader) =>
        new(reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetInt64(3), reader.GetString(4));

    private NpgsqlCommand Command(string sql, params (string Name, object Value)[] parameters)
    {
        var command = db.CreateCommand(sql);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }
        return command;
    }

    private async Task<int> ExecuteAsync(string sql, params (string Name, object Value)[] parameters)
    {
        await using var command = Command(sql, parameters);
        return await command.ExecuteNonQueryAsync();
    }

    // Serialization failures and deadlocks roll the work back completely, so running it again is safe.
    private static async Task<T> RetryAsync<T>(Func<Task<T>> work)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await work();
            }
            catch (PostgresException e) when (attempt < 5 &&
                e.SqlState is PostgresErrorCodes.SerializationFailure or PostgresErrorCodes.DeadlockDetected)
            {
                await Task.Delay(Random.Shared.Next(10, 50) * attempt);
            }
        }
    }
}
