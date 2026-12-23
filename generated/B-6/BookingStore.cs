using Npgsql;

namespace BookingService;

public static class BookingStatus
{
    public const string Pending = "pending";
    public const string Confirmed = "confirmed";
    public const string Declined = "declined";
    public const string SoldOut = "sold_out";
}

public record Booking(Guid Id, Guid EventId, string CustomerId, long AmountCents, string Status);

public record Lease(Booking Booking, Guid Token);

public record EventView(Guid Id, string Name, int Capacity, long PriceCents, long SeatsBooked);

public class BookingStore(NpgsqlDataSource db)
{
    private const string Columns = "id, event_id, customer_id, amount_cents, status";

    // Longer than the payment calls made under one lease, so that a live holder is not overtaken.
    private static readonly TimeSpan LeaseDuration = TimeSpan.FromSeconds(60);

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

    public async Task<EventView?> FindEventAsync(Guid id)
    {
        await using var command = db.CreateCommand("""
            SELECT e.name, e.capacity, e.price_cents,
                   (SELECT count(*) FROM bookings b WHERE b.event_id = e.id AND b.status = 'confirmed')
            FROM events e
            WHERE e.id = @id
            """);
        command.Parameters.AddWithValue("id", id);
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync()
            ? new EventView(id, reader.GetString(0), reader.GetInt32(1), reader.GetInt64(2), reader.GetInt64(3))
            : null;
    }

    /// <summary>
    /// Returns the booking that belongs to this key, creating it (and taking a seat) if the key is new.
    /// Returns null for a new key with an unknown event.
    /// </summary>
    public async Task<Booking?> ReserveAsync(string key, Guid? eventId, string customerId)
    {
        for (var attempt = 1; ; attempt++)
        {
            var existing = await FindByKeyAsync(key);
            if (existing is not null) return existing;
            if (eventId is null) return null;

            try
            {
                var (conflict, booking) = await TryInsertAsync(key, eventId.Value, customerId);
                if (!conflict) return booking;
                // Another request stored this key first. Our seat is rolled back; read theirs.
            }
            catch (PostgresException e) when (attempt < 5 &&
                e.SqlState is PostgresErrorCodes.DeadlockDetected or PostgresErrorCodes.SerializationFailure)
            {
                // The transaction was rolled back as a whole, so it is safe to run again.
            }

            if (attempt >= 5) throw new InvalidOperationException("Could not reserve a booking.");
        }
    }

    private async Task<(bool Conflict, Booking? Booking)> TryInsertAsync(string key, Guid eventId, string customerId)
    {
        await using var connection = await db.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();

        long price;
        string status;

        // Check and increment in one statement. The row lock makes competing requests take turns.
        await using (var take = new NpgsqlCommand(
            "UPDATE events SET seats_taken = seats_taken + 1 WHERE id = @event AND seats_taken < capacity RETURNING price_cents",
            connection, transaction))
        {
            take.Parameters.AddWithValue("event", eventId);
            if (await take.ExecuteScalarAsync() is long taken)
            {
                price = taken;
                // A free event has nothing to pay, so the booking is complete right away.
                status = price == 0 ? BookingStatus.Confirmed : BookingStatus.Pending;
            }
            else
            {
                await using var find = new NpgsqlCommand(
                    "SELECT price_cents FROM events WHERE id = @event", connection, transaction);
                find.Parameters.AddWithValue("event", eventId);
                if (await find.ExecuteScalarAsync() is not long found) return (false, null);
                price = found;
                // Saved too: a repeat of this key must get the same answer.
                status = BookingStatus.SoldOut;
            }
        }

        var booking = new Booking(Guid.NewGuid(), eventId, customerId, price, status);

        // next_attempt_at leaves the current request time to do the work before the recovery worker does.
        await using (var insert = new NpgsqlCommand("""
            INSERT INTO bookings (id, idempotency_key, event_id, customer_id, amount_cents, status, next_attempt_at)
            VALUES (@id, @key, @event, @customer, @amount, @status, now() + interval '30 seconds')
            ON CONFLICT (idempotency_key) DO NOTHING
            """, connection, transaction))
        {
            insert.Parameters.AddWithValue("id", booking.Id);
            insert.Parameters.AddWithValue("key", key);
            insert.Parameters.AddWithValue("event", eventId);
            insert.Parameters.AddWithValue("customer", customerId);
            insert.Parameters.AddWithValue("amount", price);
            insert.Parameters.AddWithValue("status", status);
            if (await insert.ExecuteNonQueryAsync() == 0) return (true, null); // disposing rolls back
        }

        await transaction.CommitAsync();
        return (false, booking);
    }

    private async Task<Booking?> FindByKeyAsync(string key)
    {
        await using var command = db.CreateCommand($"SELECT {Columns} FROM bookings WHERE idempotency_key = @key");
        command.Parameters.AddWithValue("key", key);
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync() ? Read(reader) : null;
    }

    public async Task<Booking> GetAsync(Guid id)
    {
        await using var command = db.CreateCommand($"SELECT {Columns} FROM bookings WHERE id = @id");
        command.Parameters.AddWithValue("id", id);
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync() ? Read(reader) : throw new InvalidOperationException($"Booking {id} is missing.");
    }

    /// <summary>Claims a pending booking, so that one caller at a time talks to the payment provider.</summary>
    public Task<Lease?> TryLeasePendingAsync(Guid id) => TryLeaseAsync(id, "status = 'pending'");

    /// <summary>Claims a declined booking that must be checked for a late charge.</summary>
    public Task<Lease?> TryLeaseVerificationAsync(Guid id) =>
        TryLeaseAsync(id, "status = 'declined' AND verify_after <= now()");

    private async Task<Lease?> TryLeaseAsync(Guid id, string condition)
    {
        var token = Guid.NewGuid();
        await using var command = db.CreateCommand($"""
            UPDATE bookings
            SET lock_token = @token, locked_until = now() + @duration, attempts = attempts + 1
            WHERE id = @id AND {condition} AND (locked_until IS NULL OR locked_until < now())
            RETURNING {Columns}
            """);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("token", token);
        command.Parameters.AddWithValue("duration", LeaseDuration);
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync() ? new Lease(Read(reader), token) : null;
    }

    public async Task ConfirmAsync(Guid id, string chargeId)
    {
        await using var confirm = db.CreateCommand("""
            UPDATE bookings
            SET status = 'confirmed', charge_id = @charge, lock_token = NULL, locked_until = NULL
            WHERE id = @id AND status = 'pending'
            """);
        confirm.Parameters.AddWithValue("id", id);
        confirm.Parameters.AddWithValue("charge", chargeId);
        if (await confirm.ExecuteNonQueryAsync() == 1) return;

        // If another caller declined this booking meanwhile, this charge has to be refunded.
        await using var flag = db.CreateCommand(
            "UPDATE bookings SET verify_after = now() WHERE id = @id AND status = 'declined'");
        flag.Parameters.AddWithValue("id", id);
        await flag.ExecuteNonQueryAsync();
    }

    public async Task DeclineAsync(Guid id)
    {
        // One statement: the seat is freed exactly once, together with the status change.
        // After more than one attempt an earlier charge request may still be under way, so check again later.
        await using var command = db.CreateCommand("""
            WITH declined AS (
                UPDATE bookings
                SET status = 'declined', lock_token = NULL, locked_until = NULL,
                    verify_after = CASE WHEN attempts > 1 THEN now() + interval '10 minutes' END
                WHERE id = @id AND status = 'pending'
                RETURNING event_id
            )
            UPDATE events SET seats_taken = seats_taken - 1
            FROM declined
            WHERE events.id = declined.event_id
            """);
        command.Parameters.AddWithValue("id", id);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>Gives up a lease after an unfinished attempt and schedules the next one.</summary>
    public async Task RetryLaterAsync(Lease lease)
    {
        await using var command = db.CreateCommand("""
            UPDATE bookings
            SET lock_token = NULL, locked_until = NULL,
                next_attempt_at = now() + make_interval(secs => LEAST(attempts * 10, 300)),
                verify_after = CASE WHEN verify_after IS NOT NULL
                                    THEN now() + make_interval(secs => LEAST(attempts * 10, 300)) END
            WHERE id = @id AND lock_token = @token
            """);
        command.Parameters.AddWithValue("id", lease.Booking.Id);
        command.Parameters.AddWithValue("token", lease.Token);
        await command.ExecuteNonQueryAsync();
    }

    public async Task FinishVerificationAsync(Lease lease)
    {
        await using var command = db.CreateCommand("""
            UPDATE bookings SET verify_after = NULL, lock_token = NULL, locked_until = NULL
            WHERE id = @id AND lock_token = @token
            """);
        command.Parameters.AddWithValue("id", lease.Booking.Id);
        command.Parameters.AddWithValue("token", lease.Token);
        await command.ExecuteNonQueryAsync();
    }

    public Task<List<Guid>> DuePendingAsync() => IdsAsync("""
        SELECT id FROM bookings
        WHERE status = 'pending' AND next_attempt_at <= now() AND (locked_until IS NULL OR locked_until < now())
        ORDER BY next_attempt_at
        LIMIT 20
        """);

    public Task<List<Guid>> DueVerificationAsync() => IdsAsync("""
        SELECT id FROM bookings
        WHERE status = 'declined' AND verify_after <= now() AND (locked_until IS NULL OR locked_until < now())
        ORDER BY verify_after
        LIMIT 20
        """);

    private async Task<List<Guid>> IdsAsync(string sql)
    {
        await using var command = db.CreateCommand(sql);
        await using var reader = await command.ExecuteReaderAsync();
        var ids = new List<Guid>();
        while (await reader.ReadAsync()) ids.Add(reader.GetGuid(0));
        return ids;
    }

    private static Booking Read(NpgsqlDataReader reader) => new(
        reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetInt64(3), reader.GetString(4));
}
