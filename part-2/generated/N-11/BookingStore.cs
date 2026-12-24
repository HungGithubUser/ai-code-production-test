using Npgsql;
using NpgsqlTypes;

namespace BookingService;

public static class BookingStatus
{
    /// <summary>A seat is held and the outcome of the payment is not yet known.</summary>
    public const string Pending = "pending";
    public const string Confirmed = "confirmed";
    public const string Declined = "declined";
    public const string SoldOut = "sold_out";
}

public sealed record Booking(Guid Id, Guid EventId, string CustomerId, long AmountCents, string Status, int Attempts);

public sealed record EventDetails(Guid Id, string Name, int Capacity, long PriceCents, int SeatsBooked);

/// <summary>
/// All database access. Time comparisons use the database clock, so the two service instances
/// do not depend on their own clocks agreeing.
/// </summary>
public sealed class BookingStore(NpgsqlDataSource db)
{
    // How long one worker may own a pending booking. Must be well above the payment client's timeout.
    private const string Lease = "interval '30 seconds'";

    // How long the client gets to retry before the background reconciler picks a pending booking up.
    private const string RetryDelay = "interval '60 seconds'";

    private const string Columns = "id, event_id, customer_id, amount_cents, status, attempts";

    public async Task CreateSchemaAsync(CancellationToken ct)
    {
        await using var connection = await db.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);

        // Both instances may start at once; the advisory lock makes them create the schema in turn.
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
                event_id        uuid NOT NULL REFERENCES events (id),
                idempotency_key text NOT NULL UNIQUE,
                customer_id     text NOT NULL,
                amount_cents    bigint NOT NULL,
                status          text NOT NULL CHECK (status IN ('pending', 'confirmed', 'declined', 'sold_out')),
                charge_id       text,
                attempts        integer NOT NULL DEFAULT 0,
                lock_token      uuid,
                locked_until    timestamptz,
                retry_after     timestamptz,
                verify_at       timestamptz
            );

            CREATE INDEX IF NOT EXISTS bookings_seats ON bookings (event_id) WHERE status IN ('pending', 'confirmed');
            CREATE INDEX IF NOT EXISTS bookings_retry ON bookings (retry_after) WHERE status = 'pending';
            CREATE INDEX IF NOT EXISTS bookings_verify ON bookings (verify_at) WHERE verify_at IS NOT NULL;
            """, connection, transaction);
        await command.ExecuteNonQueryAsync(ct);
        await transaction.CommitAsync(ct);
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
            SELECT e.name, e.capacity, e.price_cents,
                   (SELECT count(*)::int FROM bookings b WHERE b.event_id = e.id AND b.status = 'confirmed')
            FROM events e
            WHERE e.id = @id
            """);
        command.Parameters.AddWithValue("id", id);
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync()
            ? new EventDetails(id, reader.GetString(0), reader.GetInt32(1), reader.GetInt64(2), reader.GetInt32(3))
            : null;
    }

    public async Task<Booking?> FindByKeyAsync(string idempotencyKey)
    {
        await using var command = db.CreateCommand($"SELECT {Columns} FROM bookings WHERE idempotency_key = @key");
        command.Parameters.AddWithValue("key", idempotencyKey);
        return await ReadBookingAsync(command);
    }

    public async Task<Booking?> FindByIdAsync(Guid id)
    {
        await using var command = db.CreateCommand($"SELECT {Columns} FROM bookings WHERE id = @id");
        command.Parameters.AddWithValue("id", id);
        return await ReadBookingAsync(command);
    }

    /// <summary>
    /// Records the first request for a key: either holds a seat (pending) or stores "sold out".
    /// The event row lock serialises reservations per event, across both instances.
    /// Returns null for an unknown event. A non-null token means the caller owns the new pending booking.
    /// </summary>
    public async Task<(Booking Booking, Guid? Token)?> ReserveAsync(Guid eventId, string idempotencyKey, string customerId)
    {
        await using var connection = await db.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();

        int capacity;
        long price;
        await using (var lockEvent = new NpgsqlCommand(
            "SELECT capacity, price_cents FROM events WHERE id = @id FOR UPDATE", connection, transaction))
        {
            lockEvent.Parameters.AddWithValue("id", eventId);
            await using var reader = await lockEvent.ExecuteReaderAsync();
            if (!await reader.ReadAsync())
                return null;
            capacity = reader.GetInt32(0);
            price = reader.GetInt64(1);
        }

        long seatsTaken;
        await using (var count = new NpgsqlCommand(
            "SELECT count(*) FROM bookings WHERE event_id = @id AND status IN ('pending', 'confirmed')",
            connection, transaction))
        {
            count.Parameters.AddWithValue("id", eventId);
            seatsTaken = (long)(await count.ExecuteScalarAsync())!;
        }

        var status = seatsTaken < capacity ? BookingStatus.Pending : BookingStatus.SoldOut;
        Guid? token = status == BookingStatus.Pending ? Guid.NewGuid() : null;

        Booking? inserted;
        await using (var insert = new NpgsqlCommand($"""
            INSERT INTO bookings (id, event_id, idempotency_key, customer_id, amount_cents, status,
                                  attempts, lock_token, locked_until, retry_after)
            VALUES (@id, @event, @key, @customer, @amount, @status,
                    CASE WHEN @status = 'pending' THEN 1 ELSE 0 END, @token,
                    CASE WHEN @status = 'pending' THEN clock_timestamp() + {Lease} END,
                    CASE WHEN @status = 'pending' THEN clock_timestamp() + {RetryDelay} END)
            ON CONFLICT (idempotency_key) DO NOTHING
            RETURNING {Columns}
            """, connection, transaction))
        {
            insert.Parameters.AddWithValue("id", Guid.NewGuid());
            insert.Parameters.AddWithValue("event", eventId);
            insert.Parameters.AddWithValue("key", idempotencyKey);
            insert.Parameters.AddWithValue("customer", customerId);
            insert.Parameters.AddWithValue("amount", price);
            insert.Parameters.AddWithValue("status", NpgsqlDbType.Text, status);
            insert.Parameters.Add(new NpgsqlParameter("token", NpgsqlDbType.Uuid) { Value = (object?)token ?? DBNull.Value });
            inserted = await ReadBookingAsync(insert);
        }

        await transaction.CommitAsync();

        if (inserted is not null)
            return (inserted, token);

        // Another request with the same key got there first; its result is the result.
        return ((await FindByKeyAsync(idempotencyKey))!, null);
    }

    /// <summary>Takes ownership of a pending booking, unless someone else currently owns it.</summary>
    public async Task<(Booking Booking, Guid Token)?> TryClaimAsync(Guid id)
    {
        var token = Guid.NewGuid();
        await using var command = db.CreateCommand($"""
            UPDATE bookings
            SET lock_token = @token, locked_until = now() + {Lease}, retry_after = now() + {RetryDelay},
                attempts = attempts + 1
            WHERE id = @id AND status = 'pending' AND (locked_until IS NULL OR locked_until < now())
            RETURNING {Columns}
            """);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("token", token);
        var booking = await ReadBookingAsync(command);
        return booking is null ? null : (booking, token);
    }

    public async Task ReleaseAsync(Guid id, Guid token)
    {
        await using var command = db.CreateCommand(
            "UPDATE bookings SET locked_until = NULL WHERE id = @id AND lock_token = @token");
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("token", token);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>
    /// Confirms a paid booking. A successful charge counts even if our lease has expired, since the
    /// seat is held for as long as the booking is pending. If another worker has meanwhile recorded
    /// a decline, the booking is queued for the reconciler to refund.
    /// </summary>
    public async Task ConfirmAsync(Guid id, string? chargeId)
    {
        await using var command = db.CreateCommand("""
            UPDATE bookings
            SET status    = CASE WHEN status = 'pending' THEN 'confirmed' ELSE status END,
                charge_id = CASE WHEN status = 'pending' THEN @charge ELSE charge_id END,
                verify_at = CASE WHEN status = 'declined' THEN now() ELSE verify_at END
            WHERE id = @id
            """);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.Add(new NpgsqlParameter("charge", NpgsqlDbType.Text) { Value = (object?)chargeId ?? DBNull.Value });
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>
    /// Records a decline and frees the seat. If an earlier attempt may still be in flight at the
    /// provider, the reconciler checks later that it did not take money after all.
    /// </summary>
    public async Task DeclineAsync(Guid id, Guid token)
    {
        await using var command = db.CreateCommand("""
            UPDATE bookings
            SET status = 'declined',
                verify_at = CASE WHEN attempts > 1 THEN now() + interval '2 minutes' END
            WHERE id = @id AND status = 'pending' AND lock_token = @token
            """);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("token", token);
        await command.ExecuteNonQueryAsync();
    }

    public Task<List<Guid>> FindStalePendingAsync(CancellationToken ct) => ReadIdsAsync("""
        SELECT id FROM bookings
        WHERE status = 'pending' AND retry_after <= now() AND (locked_until IS NULL OR locked_until < now())
        ORDER BY retry_after
        LIMIT 20
        """, ct);

    public Task<List<Guid>> FindDueVerificationsAsync(CancellationToken ct) => ReadIdsAsync(
        "SELECT id FROM bookings WHERE verify_at <= now() ORDER BY verify_at LIMIT 20", ct);

    public async Task CompleteVerificationAsync(Guid id)
    {
        await using var command = db.CreateCommand("UPDATE bookings SET verify_at = NULL WHERE id = @id");
        command.Parameters.AddWithValue("id", id);
        await command.ExecuteNonQueryAsync();
    }

    public async Task PostponeVerificationAsync(Guid id)
    {
        await using var command = db.CreateCommand(
            "UPDATE bookings SET verify_at = now() + interval '1 minute' WHERE id = @id");
        command.Parameters.AddWithValue("id", id);
        await command.ExecuteNonQueryAsync();
    }

    private async Task<List<Guid>> ReadIdsAsync(string sql, CancellationToken ct)
    {
        await using var command = db.CreateCommand(sql);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var ids = new List<Guid>();
        while (await reader.ReadAsync(ct))
            ids.Add(reader.GetGuid(0));
        return ids;
    }

    private static async Task<Booking?> ReadBookingAsync(NpgsqlCommand command)
    {
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync()
            ? new Booking(reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetInt64(3),
                reader.GetString(4), reader.GetInt32(5))
            : null;
    }
}
