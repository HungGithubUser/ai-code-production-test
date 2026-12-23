using Npgsql;

namespace BookingService;

public static class BookingStatus
{
    public const string Pending = "pending";
    public const string Confirmed = "confirmed";
    public const string Declined = "declined";
    public const string SoldOut = "sold_out";
}

public sealed record Booking(Guid Id, Guid EventId, string CustomerId, int AmountCents, string Status, bool LeaseHeld);

public sealed record EventView(string EventId, string Name, int Capacity, int PriceCents, int SeatsBooked);

public sealed class BookingStore(NpgsqlDataSource dataSource)
{
    // How long one payment attempt owns a booking. Must be well above PaymentClient.Timeout.
    private const double LeaseSeconds = 60;

    private const string Columns = "id, event_id, customer_id, amount_cents, status, lease_until > now()";

    public async Task<Guid> CreateEventAsync(string name, int capacity, int priceCents)
    {
        var id = Guid.CreateVersion7();
        await using var command = dataSource.CreateCommand(
            "INSERT INTO events (id, name, capacity, price_cents) VALUES (@id, @name, @capacity, @price)");
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("name", name);
        command.Parameters.AddWithValue("capacity", capacity);
        command.Parameters.AddWithValue("price", priceCents);
        await command.ExecuteNonQueryAsync();
        return id;
    }

    public async Task<EventView?> GetEventAsync(Guid id)
    {
        await using var command = dataSource.CreateCommand("""
            SELECT name, capacity, price_cents,
                   (SELECT count(*) FROM bookings WHERE event_id = events.id AND status = 'confirmed')::int
            FROM events WHERE id = @id
            """);
        command.Parameters.AddWithValue("id", id);
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync()
            ? new EventView(id.ToString(), reader.GetString(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetInt32(3))
            : null;
    }

    /// <summary>
    /// Records the booking and takes a seat in one transaction, or returns the booking already
    /// recorded for this key. Returns null when the event does not exist.
    /// OwnsAttempt is true when the caller has just created a pending booking and holds its lease.
    /// </summary>
    public async Task<(Booking Booking, bool OwnsAttempt)?> ReserveAsync(Guid eventId, string customerId, string key)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await TryReserveAsync(eventId, customerId, key);
            }
            catch (PostgresException ex) when (attempt < 3 &&
                ex.SqlState is PostgresErrorCodes.SerializationFailure or PostgresErrorCodes.DeadlockDetected)
            {
                // The transaction was rolled back as a whole, so it is safe to run it again.
            }
        }
    }

    private async Task<(Booking, bool)?> TryReserveAsync(Guid eventId, string customerId, string key)
    {
        var id = Guid.CreateVersion7();
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();

        // A concurrent insert of the same key blocks here until the other transaction ends.
        int? amount;
        await using (var insert = new NpgsqlCommand("""
            INSERT INTO bookings (id, event_id, customer_id, idempotency_key, amount_cents, status, lease_until)
            SELECT @id, id, @customer, @key, price_cents, 'pending', now() + make_interval(secs => @lease)
            FROM events WHERE id = @event
            ON CONFLICT (event_id, customer_id, idempotency_key) DO NOTHING
            RETURNING amount_cents
            """, connection, transaction))
        {
            insert.Parameters.AddWithValue("id", id);
            insert.Parameters.AddWithValue("event", eventId);
            insert.Parameters.AddWithValue("customer", customerId);
            insert.Parameters.AddWithValue("key", key);
            insert.Parameters.AddWithValue("lease", LeaseSeconds);
            amount = (int?)await insert.ExecuteScalarAsync();
        }

        if (amount is null)
        {
            // Either this key was used before, or there is no such event.
            await transaction.RollbackAsync();
            var existing = await FindByKeyAsync(eventId, customerId, key);
            return existing is null ? null : (existing, false);
        }

        bool seatTaken;
        await using (var take = new NpgsqlCommand(
            "UPDATE events SET seats_taken = seats_taken + 1 WHERE id = @event AND seats_taken < capacity",
            connection, transaction))
        {
            take.Parameters.AddWithValue("event", eventId);
            seatTaken = await take.ExecuteNonQueryAsync() == 1;
        }

        // Sold out is saved too, so a retry of this key gets the same answer.
        // A free event needs no charge and is confirmed straight away.
        var status = !seatTaken ? BookingStatus.SoldOut
            : amount == 0 ? BookingStatus.Confirmed
            : BookingStatus.Pending;

        if (status != BookingStatus.Pending)
        {
            await using var finish = new NpgsqlCommand(
                "UPDATE bookings SET status = @status WHERE id = @id", connection, transaction);
            finish.Parameters.AddWithValue("id", id);
            finish.Parameters.AddWithValue("status", status);
            await finish.ExecuteNonQueryAsync();
        }

        await transaction.CommitAsync();
        var booking = new Booking(id, eventId, customerId, amount.Value, status, LeaseHeld: true);
        return (booking, status == BookingStatus.Pending);
    }

    private async Task<Booking?> FindByKeyAsync(Guid eventId, string customerId, string key)
    {
        await using var command = dataSource.CreateCommand(
            $"SELECT {Columns} FROM bookings WHERE event_id = @event AND customer_id = @customer AND idempotency_key = @key");
        command.Parameters.AddWithValue("event", eventId);
        command.Parameters.AddWithValue("customer", customerId);
        command.Parameters.AddWithValue("key", key);
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync() ? Read(reader) : null;
    }

    public async Task<Booking> GetAsync(Guid id)
    {
        await using var command = dataSource.CreateCommand($"SELECT {Columns} FROM bookings WHERE id = @id");
        command.Parameters.AddWithValue("id", id);
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync()
            ? Read(reader)
            : throw new InvalidOperationException($"Booking {id} does not exist.");
    }

    public async Task<bool> TryClaimAsync(Guid id)
    {
        await using var command = dataSource.CreateCommand("""
            UPDATE bookings SET lease_until = now() + make_interval(secs => @lease), updated_at = now()
            WHERE id = @id AND status = 'pending' AND lease_until <= now()
            """);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("lease", LeaseSeconds);
        return await command.ExecuteNonQueryAsync() == 1;
    }

    /// <summary>Claims unfinished bookings that are due. Other instances skip the ones claimed here.</summary>
    public async Task<List<Booking>> ClaimDueAsync(int limit)
    {
        await using var command = dataSource.CreateCommand($"""
            UPDATE bookings SET lease_until = now() + make_interval(secs => @lease), updated_at = now()
            WHERE id IN (
                SELECT id FROM bookings
                WHERE status = 'pending' AND lease_until <= now() AND next_attempt_at <= now()
                ORDER BY next_attempt_at
                LIMIT @limit
                FOR UPDATE SKIP LOCKED)
            RETURNING {Columns}
            """);
        command.Parameters.AddWithValue("lease", LeaseSeconds);
        command.Parameters.AddWithValue("limit", limit);
        await using var reader = await command.ExecuteReaderAsync();
        var bookings = new List<Booking>();
        while (await reader.ReadAsync())
        {
            bookings.Add(Read(reader));
        }

        return bookings;
    }

    public async Task ConfirmAsync(Guid id, string chargeId)
    {
        await using var command = dataSource.CreateCommand("""
            UPDATE bookings SET status = 'confirmed', charge_id = @charge, updated_at = now()
            WHERE id = @id AND status = 'pending'
            """);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("charge", chargeId);
        await command.ExecuteNonQueryAsync();
    }

    public async Task DeclineAsync(Guid id)
    {
        // One statement: the seat is given back exactly once, and only if the booking was still pending.
        await using var command = dataSource.CreateCommand("""
            WITH declined AS (
                UPDATE bookings SET status = 'declined', updated_at = now()
                WHERE id = @id AND status = 'pending'
                RETURNING event_id)
            UPDATE events SET seats_taken = seats_taken - 1
            FROM declined WHERE events.id = declined.event_id
            """);
        command.Parameters.AddWithValue("id", id);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>The outcome is unknown: keep the seat, release the lease and try again later.</summary>
    public async Task DeferAsync(Guid id)
    {
        await using var command = dataSource.CreateCommand("""
            UPDATE bookings SET
                attempts = attempts + 1,
                lease_until = now(),
                next_attempt_at = now() + make_interval(secs => least(300, power(2, least(attempts + 1, 9)))),
                updated_at = now()
            WHERE id = @id AND status = 'pending'
            """);
        command.Parameters.AddWithValue("id", id);
        await command.ExecuteNonQueryAsync();
    }

    private static Booking Read(NpgsqlDataReader reader) => new(
        reader.GetGuid(0),
        reader.GetGuid(1),
        reader.GetString(2),
        reader.GetInt32(3),
        reader.GetString(4),
        reader.GetBoolean(5));
}
