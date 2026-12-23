using Npgsql;

namespace BookingService;

public static class BookingStatus
{
    public const string Pending = "pending";
    public const string Confirmed = "confirmed";
    public const string Declined = "declined";
    public const string SoldOut = "sold_out";
    public const string Expired = "expired";
}

public sealed record Booking(Guid Id, Guid EventId, string CustomerId, string Status, long AmountCents);

public sealed record Lease(Booking Booking, Guid Token);

public sealed record EventInfo(Guid Id, string Name, int Capacity, long PriceCents, long SeatsBooked);

public sealed class BookingStore(NpgsqlDataSource db)
{
    private const string Columns = "id, event_id, customer_id, status, amount_cents";

    // Longer than the slowest thing done under a lease (a lookup plus a refund, 10 s each).
    private static readonly TimeSpan LeaseDuration = TimeSpan.FromSeconds(30);

    public async Task<Guid> CreateEventAsync(string name, int capacity, long priceCents)
    {
        var id = Guid.NewGuid();
        await ExecuteAsync(
            "INSERT INTO events (id, name, capacity, price_cents) VALUES (@id, @name, @capacity, @price)",
            ("id", id), ("name", name), ("capacity", capacity), ("price", priceCents));
        return id;
    }

    public async Task<EventInfo?> GetEventAsync(Guid id)
    {
        await using var command = Command(
            """
            SELECT e.id, e.name, e.capacity, e.price_cents,
                   (SELECT count(*) FROM bookings b WHERE b.event_id = e.id AND b.status = 'confirmed')
            FROM events e WHERE e.id = @id
            """,
            ("id", id));
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync()
            ? new EventInfo(reader.GetGuid(0), reader.GetString(1), reader.GetInt32(2), reader.GetInt64(3), reader.GetInt64(4))
            : null;
    }

    /// <summary>
    /// Returns the booking for this (event, customer, key), creating it and holding a seat if it is new.
    /// The event must exist.
    /// </summary>
    public Task<Guid> ReserveAsync(Guid eventId, string customerId, string key) =>
        Database.RetryOnConflictAsync(async () =>
        {
            var id = Guid.NewGuid();
            await using var connection = await db.OpenConnectionAsync();
            await using var transaction = await connection.BeginTransactionAsync();

            // A concurrent insert of the same key waits here until the first one commits.
            await using var insert = new NpgsqlCommand(
                """
                INSERT INTO bookings (id, event_id, customer_id, idempotency_key, status, amount_cents, next_check_at)
                SELECT @id, e.id, @customer, @key, 'pending', e.price_cents, now() + interval '15 seconds'
                FROM events e WHERE e.id = @event
                ON CONFLICT (event_id, customer_id, idempotency_key) DO NOTHING
                """, connection, transaction);
            insert.Parameters.AddWithValue("id", id);
            insert.Parameters.AddWithValue("event", eventId);
            insert.Parameters.AddWithValue("customer", customerId);
            insert.Parameters.AddWithValue("key", key);

            if (await insert.ExecuteNonQueryAsync() == 0)
            {
                await using var select = new NpgsqlCommand(
                    "SELECT id FROM bookings WHERE event_id = @event AND customer_id = @customer AND idempotency_key = @key",
                    connection, transaction);
                select.Parameters.AddWithValue("event", eventId);
                select.Parameters.AddWithValue("customer", customerId);
                select.Parameters.AddWithValue("key", key);
                var existing = (Guid)(await select.ExecuteScalarAsync())!;
                await transaction.CommitAsync();
                return existing;
            }

            await using var takeSeat = new NpgsqlCommand(
                "UPDATE events SET seats_taken = seats_taken + 1 WHERE id = @event AND seats_taken < capacity",
                connection, transaction);
            takeSeat.Parameters.AddWithValue("event", eventId);

            if (await takeSeat.ExecuteNonQueryAsync() == 0)
            {
                await using var soldOut = new NpgsqlCommand(
                    "UPDATE bookings SET status = 'sold_out', closed_at = now(), next_check_at = NULL WHERE id = @id",
                    connection, transaction);
                soldOut.Parameters.AddWithValue("id", id);
                await soldOut.ExecuteNonQueryAsync();
            }

            await transaction.CommitAsync();
            return id;
        });

    public async Task<Booking> GetAsync(Guid id)
    {
        await using var command = Command($"SELECT {Columns} FROM bookings WHERE id = @id", ("id", id));
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync()
            ? Read(reader)
            : throw new InvalidOperationException($"Booking {id} does not exist.");
    }

    /// <summary>Claims a pending booking for a charge attempt by a request. Null if someone else has it.</summary>
    public async Task<Lease?> TryClaimForChargeAsync(Guid id)
    {
        var token = Guid.NewGuid();
        await using var command = Command(
            $"""
            UPDATE bookings
            SET lease_token = @token, lease_until = now() + @lease,
                last_attempt_at = now(), next_check_at = now() + interval '15 seconds'
            WHERE id = @id AND status = 'pending' AND lease_until <= now()
            RETURNING {Columns}
            """,
            ("id", id), ("token", token), ("lease", LeaseDuration));
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync() ? new Lease(Read(reader), token) : null;
    }

    /// <summary>Claims one booking that the reconciler should look at.</summary>
    public async Task<Lease?> TryClaimDueAsync()
    {
        var token = Guid.NewGuid();
        await using var command = Command(
            $"""
            UPDATE bookings
            SET lease_token = @token, lease_until = now() + @lease, next_check_at = now() + interval '30 seconds'
            WHERE id = (
                SELECT id FROM bookings
                WHERE next_check_at <= now() AND lease_until <= now()
                ORDER BY next_check_at
                LIMIT 1
                FOR UPDATE SKIP LOCKED)
            RETURNING {Columns}
            """,
            ("token", token), ("lease", LeaseDuration));
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync() ? new Lease(Read(reader), token) : null;
    }

    public Task ReleaseAsync(Lease lease) => ExecuteAsync(
        "UPDATE bookings SET lease_token = NULL, lease_until = '-infinity' WHERE id = @id AND lease_token = @token",
        ("id", lease.Booking.Id), ("token", lease.Token));

    /// <summary>Records a successful payment.</summary>
    public async Task ConfirmAsync(Guid id, string? chargeId)
    {
        var confirmed = await ExecuteAsync(
            """
            UPDATE bookings SET status = 'confirmed', charge_id = @charge, next_check_at = NULL
            WHERE id = @id AND status = 'pending'
            """,
            ("id", id), ("charge", (object?)chargeId ?? DBNull.Value));

        if (confirmed == 0)
        {
            // Money arrived for a booking that no longer holds a seat: have the reconciler refund it.
            await ExecuteAsync(
                """
                UPDATE bookings SET closed_at = now(), next_check_at = now()
                WHERE id = @id AND status IN ('expired', 'declined')
                """,
                ("id", id));
        }
    }

    public Task DeclineAsync(Guid id) => CloseAsync(
        """
        UPDATE bookings SET status = 'declined', closed_at = now(), next_check_at = NULL
        WHERE id = @id AND status = 'pending'
        RETURNING event_id
        """,
        ("id", id));

    /// <summary>
    /// Gives up on a pending booking that nobody has retried for a while. It stays on the
    /// reconciler's list so that a charge which turns up late is refunded.
    /// </summary>
    public Task ExpireAsync(Guid id, TimeSpan abandonAfter) => CloseAsync(
        """
        UPDATE bookings SET status = 'expired', closed_at = now(), next_check_at = now() + interval '30 seconds'
        WHERE id = @id AND status = 'pending' AND coalesce(last_attempt_at, created_at) <= now() - @abandon
        RETURNING event_id
        """,
        ("id", id), ("abandon", abandonAfter));

    public Task RecordRefundRequestAsync(Guid bookingId, string chargeId) => ExecuteAsync(
        "INSERT INTO refunds (charge_id, booking_id) VALUES (@charge, @booking) ON CONFLICT (charge_id) DO NOTHING",
        ("charge", chargeId), ("booking", bookingId));

    public Task RecordRefundCompletedAsync(string chargeId) => ExecuteAsync(
        "UPDATE refunds SET completed_at = now() WHERE charge_id = @charge AND completed_at IS NULL",
        ("charge", chargeId));

    /// <summary>
    /// Plans the next look for late charges on a closed booking. Watching stops after 24 hours,
    /// but only once a check has succeeded and left nothing to refund.
    /// </summary>
    public Task ScheduleWatchAsync(Guid id, bool clean) => ExecuteAsync(
        """
        UPDATE bookings SET next_check_at = CASE
            WHEN @clean AND now() > closed_at + interval '24 hours' THEN NULL
            ELSE now() + least(greatest((now() - closed_at) / 2, interval '30 seconds'), interval '1 hour')
        END
        WHERE id = @id AND status IN ('expired', 'declined')
        """,
        ("id", id), ("clean", clean));

    // Closing a booking and freeing its seat happen together, and only once.
    private Task<bool> CloseAsync(string closeSql, params (string Name, object Value)[] parameters) =>
        Database.RetryOnConflictAsync(async () =>
        {
            await using var connection = await db.OpenConnectionAsync();
            await using var transaction = await connection.BeginTransactionAsync();

            await using var close = new NpgsqlCommand(closeSql, connection, transaction);
            foreach (var (name, value) in parameters)
            {
                close.Parameters.AddWithValue(name, value);
            }

            if (await close.ExecuteScalarAsync() is not Guid eventId)
            {
                return false;
            }

            await using var free = new NpgsqlCommand(
                "UPDATE events SET seats_taken = seats_taken - 1 WHERE id = @event", connection, transaction);
            free.Parameters.AddWithValue("event", eventId);
            await free.ExecuteNonQueryAsync();

            await transaction.CommitAsync();
            return true;
        });

    private Task<int> ExecuteAsync(string sql, params (string Name, object Value)[] parameters) =>
        Database.RetryOnConflictAsync(async () =>
        {
            await using var command = Command(sql, parameters);
            return await command.ExecuteNonQueryAsync();
        });

    private NpgsqlCommand Command(string sql, params (string Name, object Value)[] parameters)
    {
        var command = db.CreateCommand(sql);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        return command;
    }

    private static Booking Read(NpgsqlDataReader reader) =>
        new(reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetString(3), reader.GetInt64(4));
}
