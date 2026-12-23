using Npgsql;

namespace BookingService;

public static class BookingStatus
{
    public const string Pending = "pending";
    public const string Confirmed = "confirmed";
    public const string Declined = "declined";
    public const string SoldOut = "sold_out";
}

public sealed record Booking(
    Guid Id, Guid EventId, string CustomerId, long AmountCents, string Status, Guid LeaseToken);

public sealed record EventDetails(
    string EventId, string Name, int Capacity, long PriceCents, long SeatsBooked);

public enum CreateOutcome { Created, KeyAlreadyUsed, EventNotFound }

public sealed class Store(NpgsqlDataSource dataSource)
{
    // How long one attempt owns a pending booking. It must be well above the
    // payment timeout, so that two attempts never call the provider at once.
    private const string Lease = "interval '30 seconds'";
    private const string RecoveryDelay = "interval '30 seconds'";
    private const string Columns = "id, event_id, customer_id, amount_cents, status, lease_token";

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
            FROM events e
            WHERE e.id = @id
            """);
        command.Parameters.AddWithValue("id", id);
        await using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync())
        {
            return null;
        }

        return new EventDetails(
            id.ToString(), reader.GetString(0), reader.GetInt32(1), reader.GetInt64(2), reader.GetInt64(3));
    }

    /// <summary>
    /// Records the booking and takes a seat in one transaction. A created booking
    /// that is still pending is leased to the caller, who must now charge for it.
    /// </summary>
    public async Task<(CreateOutcome Outcome, Booking? Booking)> CreateBookingAsync(
        byte[] keyHash, string idempotencyKey, Guid eventId, string customerId)
    {
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();

        long price;
        await using (var command = new NpgsqlCommand(
            "SELECT price_cents FROM events WHERE id = @id", connection, transaction))
        {
            command.Parameters.AddWithValue("id", eventId);
            if (await command.ExecuteScalarAsync() is not long found)
            {
                return (CreateOutcome.EventNotFound, null);
            }

            price = found;
        }

        var booking = new Booking(
            Guid.NewGuid(), eventId, customerId, price, BookingStatus.Pending, Guid.NewGuid());

        // Waits for a concurrent insert of the same key to commit or roll back.
        await using (var command = new NpgsqlCommand($"""
            INSERT INTO bookings (id, key_hash, idempotency_key, event_id, customer_id,
                                  amount_cents, status, locked_until, lease_token)
            VALUES (@id, @hash, @key, @event, @customer, @amount, 'pending', now() + {Lease}, @token)
            ON CONFLICT (key_hash) DO NOTHING
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("id", booking.Id);
            command.Parameters.AddWithValue("hash", keyHash);
            command.Parameters.AddWithValue("key", idempotencyKey);
            command.Parameters.AddWithValue("event", eventId);
            command.Parameters.AddWithValue("customer", customerId);
            command.Parameters.AddWithValue("amount", price);
            command.Parameters.AddWithValue("token", booking.LeaseToken);
            if (await command.ExecuteNonQueryAsync() == 0)
            {
                return (CreateOutcome.KeyAlreadyUsed, null);
            }
        }

        bool seatTaken;
        await using (var command = new NpgsqlCommand(
            "UPDATE events SET seats_held = seats_held + 1 WHERE id = @id AND seats_held < capacity",
            connection, transaction))
        {
            command.Parameters.AddWithValue("id", eventId);
            seatTaken = await command.ExecuteNonQueryAsync() == 1;
        }

        // A free event needs no payment, so its booking is confirmed at once.
        var status = !seatTaken ? BookingStatus.SoldOut
            : price == 0 ? BookingStatus.Confirmed
            : BookingStatus.Pending;

        if (status != BookingStatus.Pending)
        {
            await using var command = new NpgsqlCommand(
                "UPDATE bookings SET status = @status WHERE id = @id", connection, transaction);
            command.Parameters.AddWithValue("status", status);
            command.Parameters.AddWithValue("id", booking.Id);
            await command.ExecuteNonQueryAsync();
        }

        await transaction.CommitAsync();
        return (CreateOutcome.Created, booking with { Status = status });
    }

    public async Task<Booking?> FindByKeyAsync(byte[] keyHash)
    {
        await using var command = dataSource.CreateCommand(
            $"SELECT {Columns} FROM bookings WHERE key_hash = @hash");
        command.Parameters.AddWithValue("hash", keyHash);
        return await ReadBookingAsync(command);
    }

    public async Task<Booking> GetBookingAsync(Guid id)
    {
        await using var command = dataSource.CreateCommand($"SELECT {Columns} FROM bookings WHERE id = @id");
        command.Parameters.AddWithValue("id", id);
        return await ReadBookingAsync(command)
            ?? throw new InvalidOperationException($"Booking {id} does not exist.");
    }

    /// <summary>Leases a pending booking that no other attempt is working on.</summary>
    public async Task<Booking?> TryClaimAsync(Guid id)
    {
        await using var command = dataSource.CreateCommand($"""
            UPDATE bookings
            SET locked_until = now() + {Lease}, lease_token = @token, last_attempt_at = now()
            WHERE id = @id AND status = 'pending' AND locked_until <= now()
            RETURNING {Columns}
            """);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("token", Guid.NewGuid());
        return await ReadBookingAsync(command);
    }

    /// <summary>Leases the longest-waiting pending booking that is due for recovery.</summary>
    public async Task<Booking?> TryClaimStaleAsync()
    {
        await using var command = dataSource.CreateCommand($"""
            UPDATE bookings
            SET locked_until = now() + {Lease}, lease_token = @token, last_attempt_at = now()
            WHERE id = (
                SELECT id FROM bookings
                WHERE status = 'pending'
                  AND locked_until <= now()
                  AND last_attempt_at <= now() - {RecoveryDelay}
                ORDER BY last_attempt_at
                LIMIT 1
                FOR UPDATE SKIP LOCKED)
            RETURNING {Columns}
            """);
        command.Parameters.AddWithValue("token", Guid.NewGuid());
        return await ReadBookingAsync(command);
    }

    public async Task ConfirmAsync(Guid id, string chargeId)
    {
        await using var command = dataSource.CreateCommand(
            "UPDATE bookings SET status = 'confirmed', charge_id = @charge WHERE id = @id AND status = 'pending'");
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("charge", chargeId);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>Marks the booking declined and frees its seat, at most once.</summary>
    public async Task DeclineAsync(Guid id)
    {
        await using var command = dataSource.CreateCommand("""
            WITH declined AS (
                UPDATE bookings SET status = 'declined'
                WHERE id = @id AND status = 'pending'
                RETURNING event_id)
            UPDATE events SET seats_held = seats_held - 1
            FROM declined
            WHERE events.id = declined.event_id
            """);
        command.Parameters.AddWithValue("id", id);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>Gives up the lease so that a retry can proceed without waiting for it to expire.</summary>
    public async Task ReleaseAsync(Guid id, Guid leaseToken)
    {
        await using var command = dataSource.CreateCommand(
            "UPDATE bookings SET locked_until = now() WHERE id = @id AND lease_token = @token AND status = 'pending'");
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("token", leaseToken);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<Booking?> ReadBookingAsync(NpgsqlCommand command)
    {
        await using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync())
        {
            return null;
        }

        return new Booking(
            reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2),
            reader.GetInt64(3), reader.GetString(4), reader.GetGuid(5));
    }
}
