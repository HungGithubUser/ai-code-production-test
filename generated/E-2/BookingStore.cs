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

public sealed record EventView(Guid Id, string Name, int Capacity, long PriceCents, long SeatsBooked);

public sealed record Booking(Guid Id, Guid EventId, string CustomerId, string Status, long AmountCents)
{
    /// <summary>Used both as the provider's idempotency key and as the charge reference.</summary>
    public string PaymentReference => $"booking-{Id:D}";
}

/// <summary><see cref="LeaseToken"/> is set when this call created the booking and therefore owns it.</summary>
public sealed record Reservation(Booking Booking, Guid? LeaseToken);

public sealed record Claim(Booking Booking, Guid LeaseToken, bool PastChargeWindow, bool MayExpire);

public sealed class BookingStore(NpgsqlDataSource dataSource)
{
    private const string BookingColumns = "id, event_id, customer_id, status, amount_cents";

    public async Task CreateEventAsync(Guid id, string name, int capacity, long priceCents)
    {
        await using var command = dataSource.CreateCommand(
            "INSERT INTO events (id, name, capacity, price_cents) VALUES (@id, @name, @capacity, @price)");
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("name", name);
        command.Parameters.AddWithValue("capacity", capacity);
        command.Parameters.AddWithValue("price", priceCents);
        await command.ExecuteNonQueryAsync();
    }

    public async Task<EventView?> GetEventAsync(Guid id)
    {
        await using var command = dataSource.CreateCommand("""
            SELECT e.id, e.name, e.capacity, e.price_cents,
                   (SELECT count(*) FROM bookings b WHERE b.event_id = e.id AND b.status = 'confirmed')
            FROM events e
            WHERE e.id = @id
            """);
        command.Parameters.AddWithValue("id", id);
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync()
            ? new EventView(reader.GetGuid(0), reader.GetString(1), reader.GetInt32(2), reader.GetInt64(3), reader.GetInt64(4))
            : null;
    }

    /// <summary>
    /// Saves the booking and takes a seat in one transaction, or returns the booking already saved
    /// for this key. Returns null when the event does not exist.
    /// </summary>
    public Task<Reservation?> ReserveAsync(Guid eventId, string customerId, string idempotencyKey) =>
        RetryOnConflictAsync<Reservation?>(async () =>
        {
            var id = Guid.NewGuid();
            var token = Guid.NewGuid();

            await using var connection = await dataSource.OpenConnectionAsync();
            await using var transaction = await connection.BeginTransactionAsync();

            // A concurrent request with the same key blocks here until the first one commits.
            await using var insert = new NpgsqlCommand($"""
                INSERT INTO bookings (id, event_id, customer_id, idempotency_key, status, amount_cents, lease_token, lease_until)
                SELECT @id, e.id, @customer, @key, 'pending', e.price_cents, @token, now() + @lease
                FROM events e
                WHERE e.id = @event
                ON CONFLICT (event_id, customer_id, idempotency_key) DO NOTHING
                RETURNING {BookingColumns}
                """, connection, transaction);
            insert.Parameters.AddWithValue("id", id);
            insert.Parameters.AddWithValue("event", eventId);
            insert.Parameters.AddWithValue("customer", customerId);
            insert.Parameters.AddWithValue("key", idempotencyKey);
            insert.Parameters.AddWithValue("token", token);
            insert.Parameters.AddWithValue("lease", Timing.Lease);

            var booking = await ReadBookingAsync(insert);
            if (booking is null)
            {
                await using var select = new NpgsqlCommand($"""
                    SELECT {BookingColumns} FROM bookings
                    WHERE event_id = @event AND customer_id = @customer AND idempotency_key = @key
                    """, connection, transaction);
                select.Parameters.AddWithValue("event", eventId);
                select.Parameters.AddWithValue("customer", customerId);
                select.Parameters.AddWithValue("key", idempotencyKey);
                var existing = await ReadBookingAsync(select);
                return existing is null ? null : new Reservation(existing, null);
            }

            await using var takeSeat = new NpgsqlCommand(
                "UPDATE events SET seats_taken = seats_taken + 1 WHERE id = @event AND seats_taken < capacity",
                connection, transaction);
            takeSeat.Parameters.AddWithValue("event", eventId);
            var seatTaken = await takeSeat.ExecuteNonQueryAsync() == 1;

            // Sold out is saved too, so that a retry with this key gets the same answer.
            // A free booking needs no payment and is confirmed right away.
            var status = !seatTaken ? BookingStatus.SoldOut
                : booking.AmountCents == 0 ? BookingStatus.Confirmed
                : BookingStatus.Pending;

            if (status != BookingStatus.Pending)
            {
                await using var finish = new NpgsqlCommand(
                    "UPDATE bookings SET status = @status, lease_token = NULL WHERE id = @id",
                    connection, transaction);
                finish.Parameters.AddWithValue("status", status);
                finish.Parameters.AddWithValue("id", id);
                await finish.ExecuteNonQueryAsync();
            }

            await transaction.CommitAsync();
            return new Reservation(
                booking with { Status = status },
                status == BookingStatus.Pending ? token : null);
        });

    public async Task<Booking> GetBookingAsync(Guid id)
    {
        await using var command = dataSource.CreateCommand($"SELECT {BookingColumns} FROM bookings WHERE id = @id");
        command.Parameters.AddWithValue("id", id);
        return await ReadBookingAsync(command)
            ?? throw new InvalidOperationException($"Booking {id} does not exist.");
    }

    /// <summary>
    /// Takes over a pending booking to charge it. Returns null when someone else owns it,
    /// it is no longer pending, or it is too old to be charged.
    /// </summary>
    public async Task<Guid?> TryClaimForChargeAsync(Guid id)
    {
        var token = Guid.NewGuid();
        await using var command = dataSource.CreateCommand("""
            UPDATE bookings
            SET lease_token = @token, lease_until = now() + @lease, last_charge_at = now(), attempts = attempts + 1
            WHERE id = @id AND status = 'pending' AND lease_until <= now() AND created_at > now() - @window
            """);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("token", token);
        command.Parameters.AddWithValue("lease", Timing.Lease);
        command.Parameters.AddWithValue("window", Timing.ChargeWindow);
        return await command.ExecuteNonQueryAsync() == 1 ? token : null;
    }

    /// <summary>Takes over one abandoned pending booking that is due, skipping those other instances hold.</summary>
    public async Task<Claim?> ClaimDueAsync()
    {
        var token = Guid.NewGuid();
        await using var command = dataSource.CreateCommand($"""
            UPDATE bookings
            SET lease_token = @token,
                lease_until = now() + @lease,
                attempts = attempts + 1,
                last_charge_at = CASE WHEN created_at > now() - @window THEN now() ELSE last_charge_at END
            WHERE id = (
                SELECT id FROM bookings
                WHERE status = 'pending' AND lease_until <= now() AND next_attempt_at <= now()
                ORDER BY next_attempt_at
                FOR UPDATE SKIP LOCKED
                LIMIT 1)
            RETURNING {BookingColumns},
                      created_at <= now() - @window,
                      created_at <= now() - @window AND last_charge_at <= now() - @quiet
            """);
        command.Parameters.AddWithValue("token", token);
        command.Parameters.AddWithValue("lease", Timing.Lease);
        command.Parameters.AddWithValue("window", Timing.ChargeWindow);
        command.Parameters.AddWithValue("quiet", Timing.QuietPeriod);
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync()
            ? new Claim(Map(reader), token, reader.GetBoolean(5), reader.GetBoolean(6))
            : null;
    }

    public async Task ConfirmAsync(Guid id, string chargeId)
    {
        await using var command = dataSource.CreateCommand("""
            UPDATE bookings SET status = 'confirmed', charge_id = @charge, lease_token = NULL
            WHERE id = @id AND status = 'pending'
            """);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("charge", chargeId);
        if (await command.ExecuteNonQueryAsync() == 1)
        {
            return;
        }

        // The seat was given up in the meantime but money was taken: have it refunded.
        await using var refund = dataSource.CreateCommand("""
            UPDATE bookings SET refund_check_at = now()
            WHERE id = @id AND status IN ('expired', 'declined')
            """);
        refund.Parameters.AddWithValue("id", id);
        await refund.ExecuteNonQueryAsync();
    }

    public Task DeclineAsync(Guid id) => ReleaseSeatAsync("""
        WITH released AS (
            UPDATE bookings SET status = 'declined', lease_token = NULL
            WHERE id = @id AND status = 'pending'
            RETURNING event_id)
        UPDATE events SET seats_taken = seats_taken - 1
        FROM released WHERE events.id = released.event_id
        """, command => command.Parameters.AddWithValue("id", id));

    public Task ExpireAsync(Guid id, Guid leaseToken) => ReleaseSeatAsync("""
        WITH released AS (
            UPDATE bookings SET status = 'expired', lease_token = NULL, refund_check_at = now() + @delay
            WHERE id = @id AND status = 'pending' AND lease_token = @token
            RETURNING event_id)
        UPDATE events SET seats_taken = seats_taken - 1
        FROM released WHERE events.id = released.event_id
        """, command =>
        {
            command.Parameters.AddWithValue("id", id);
            command.Parameters.AddWithValue("token", leaseToken);
            command.Parameters.AddWithValue("delay", Timing.LateChargeCheckDelay);
        });

    /// <summary>Gives up the lease after an unknown outcome. The reconciler backs off; a client may retry at once.</summary>
    public async Task DeferAsync(Guid id, Guid leaseToken)
    {
        await using var command = dataSource.CreateCommand("""
            UPDATE bookings
            SET lease_token = NULL,
                lease_until = now(),
                next_attempt_at = now() + make_interval(secs => LEAST(300, 5 * power(2, LEAST(attempts, 6))))
            WHERE id = @id AND status = 'pending' AND lease_token = @token
            """);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("token", leaseToken);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>Takes one due refund check. If it is not completed, it comes due again after the lease.</summary>
    public async Task<Booking?> ClaimRefundCheckAsync()
    {
        await using var command = dataSource.CreateCommand($"""
            UPDATE bookings SET refund_check_at = now() + @lease
            WHERE id = (
                SELECT id FROM bookings
                WHERE refund_check_at <= now() AND status IN ('expired', 'declined')
                ORDER BY refund_check_at
                FOR UPDATE SKIP LOCKED
                LIMIT 1)
            RETURNING {BookingColumns}
            """);
        command.Parameters.AddWithValue("lease", Timing.Lease);
        return await ReadBookingAsync(command);
    }

    public async Task CompleteRefundCheckAsync(Guid id)
    {
        await using var command = dataSource.CreateCommand("UPDATE bookings SET refund_check_at = NULL WHERE id = @id");
        command.Parameters.AddWithValue("id", id);
        await command.ExecuteNonQueryAsync();
    }

    private Task ReleaseSeatAsync(string sql, Action<NpgsqlCommand> bind) =>
        RetryOnConflictAsync(async () =>
        {
            await using var command = dataSource.CreateCommand(sql);
            bind(command);
            return await command.ExecuteNonQueryAsync();
        });

    /// <summary>Serialization failures and deadlocks roll the transaction back, so it is safe to run it again.</summary>
    private static async Task<T> RetryOnConflictAsync<T>(Func<Task<T>> action)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await action();
            }
            catch (PostgresException e) when (attempt < 5 &&
                e.SqlState is PostgresErrorCodes.SerializationFailure or PostgresErrorCodes.DeadlockDetected)
            {
                await Task.Delay(Random.Shared.Next(10, 50) * attempt);
            }
        }
    }

    private static async Task<Booking?> ReadBookingAsync(NpgsqlCommand command)
    {
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync() ? Map(reader) : null;
    }

    private static Booking Map(NpgsqlDataReader reader) =>
        new(reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetString(3), reader.GetInt64(4));
}
