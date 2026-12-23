using Npgsql;

namespace BookingService;

public static class BookingStatus
{
    public const string Pending = "pending";
    public const string Confirmed = "confirmed";
    public const string Declined = "declined";
    public const string SoldOut = "sold_out";
}

public record Event(Guid Id, string Name, int Capacity, long PriceCents, long SeatsBooked);

public record Booking(Guid Id, Guid EventId, string CustomerId, long AmountCents, string Status, int Attempts)
{
    /// <summary>Set when the caller owns the right to charge this booking.</summary>
    public Guid? LeaseToken { get; init; }

    /// <summary>Used both as the provider's idempotency key and as the charge reference.</summary>
    public string PaymentReference => $"booking-{Id}";
}

public class BookingStore(NpgsqlDataSource db)
{
    private const string Columns = "id, event_id, customer_id, amount_cents, status, attempts";

    // Must be comfortably longer than the payment provider timeout.
    private const string Lease = "interval '30 seconds'";

    public async Task<Guid> CreateEventAsync(string name, int capacity, long priceCents)
    {
        var id = Guid.CreateVersion7();
        await using var command = db.CreateCommand(
            "INSERT INTO events (id, name, capacity, price_cents) VALUES (@id, @name, @capacity, @price)");
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("name", name);
        command.Parameters.AddWithValue("capacity", capacity);
        command.Parameters.AddWithValue("price", priceCents);
        await command.ExecuteNonQueryAsync();
        return id;
    }

    public async Task<Event?> FindEventAsync(Guid id)
    {
        await using var command = db.CreateCommand("""
            SELECT name, capacity, price_cents,
                   (SELECT count(*) FROM bookings WHERE event_id = events.id AND status = 'confirmed')
            FROM events WHERE id = @id
            """);
        command.Parameters.AddWithValue("id", id);
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync()
            ? new Event(id, reader.GetString(0), reader.GetInt32(1), reader.GetInt64(2), reader.GetInt64(3))
            : null;
    }

    public async Task<Booking?> FindByKeyAsync(string idempotencyKey)
    {
        await using var command = db.CreateCommand($"SELECT {Columns} FROM bookings WHERE idempotency_key = @key");
        command.Parameters.AddWithValue("key", idempotencyKey);
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync() ? Read(reader) : null;
    }

    /// <summary>
    /// Records the request and holds a seat, atomically. Returns null if the key is already taken.
    /// The result is either pending (leased to the caller) or sold_out.
    /// </summary>
    public async Task<Booking?> TryCreateAsync(string idempotencyKey, Guid eventId, string customerId, long amountCents)
    {
        var id = Guid.CreateVersion7();
        var token = Guid.NewGuid();

        await using var connection = await db.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();

        // A concurrent insert of the same key waits here until the other transaction ends.
        await using (var insert = new NpgsqlCommand($"""
            INSERT INTO bookings (id, idempotency_key, event_id, customer_id, amount_cents, status,
                                  attempts, lease_token, lease_until)
            VALUES (@id, @key, @event, @customer, @amount, 'pending', 1, @token, now() + {Lease})
            ON CONFLICT (idempotency_key) DO NOTHING
            """, connection, transaction))
        {
            insert.Parameters.AddWithValue("id", id);
            insert.Parameters.AddWithValue("key", idempotencyKey);
            insert.Parameters.AddWithValue("event", eventId);
            insert.Parameters.AddWithValue("customer", customerId);
            insert.Parameters.AddWithValue("amount", amountCents);
            insert.Parameters.AddWithValue("token", token);
            if (await insert.ExecuteNonQueryAsync() == 0)
                return null;
        }

        bool seatHeld;
        await using (var hold = new NpgsqlCommand(
            "UPDATE events SET seats_held = seats_held + 1 WHERE id = @event AND seats_held < capacity",
            connection, transaction))
        {
            hold.Parameters.AddWithValue("event", eventId);
            seatHeld = await hold.ExecuteNonQueryAsync() == 1;
        }

        if (!seatHeld)
        {
            await using var soldOut = new NpgsqlCommand(
                "UPDATE bookings SET status = 'sold_out', lease_token = NULL WHERE id = @id", connection, transaction);
            soldOut.Parameters.AddWithValue("id", id);
            await soldOut.ExecuteNonQueryAsync();
        }

        await transaction.CommitAsync();

        return new Booking(id, eventId, customerId, amountCents,
            seatHeld ? BookingStatus.Pending : BookingStatus.SoldOut, 1)
        {
            LeaseToken = seatHeld ? token : null
        };
    }

    /// <summary>Takes over a pending booking that nobody is working on.</summary>
    public async Task<Booking?> TryClaimAsync(Guid id)
    {
        var token = Guid.NewGuid();
        await using var command = db.CreateCommand($"""
            UPDATE bookings SET lease_token = @token, lease_until = now() + {Lease}, attempts = attempts + 1
            WHERE id = @id AND status = 'pending' AND lease_until <= now()
            RETURNING {Columns}
            """);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("token", token);
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync() ? Read(reader) with { LeaseToken = token } : null;
    }

    /// <summary>Claims a pending booking that was left behind. The delay gives the client's own retry priority.</summary>
    public async Task<Booking?> TryClaimAbandonedAsync()
    {
        var token = Guid.NewGuid();
        await using var command = db.CreateCommand($"""
            UPDATE bookings SET lease_token = @token, lease_until = now() + {Lease}, attempts = attempts + 1
            WHERE id = (SELECT id FROM bookings
                        WHERE status = 'pending' AND lease_until < now() - interval '10 seconds'
                        ORDER BY lease_until
                        LIMIT 1
                        FOR UPDATE SKIP LOCKED)
            RETURNING {Columns}
            """);
        command.Parameters.AddWithValue("token", token);
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync() ? Read(reader) with { LeaseToken = token } : null;
    }

    /// <summary>The outcome is unknown: keep the seat and let someone try again.</summary>
    public async Task ReleaseAsync(Booking booking)
    {
        await using var command = db.CreateCommand(
            "UPDATE bookings SET lease_until = now() WHERE id = @id AND status = 'pending' AND lease_token = @token");
        command.Parameters.AddWithValue("id", booking.Id);
        command.Parameters.AddWithValue("token", booking.LeaseToken!.Value);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>Records a successful charge.</summary>
    public async Task ConfirmAsync(Guid id, string chargeId)
    {
        await using (var confirm = db.CreateCommand(
            "UPDATE bookings SET status = 'confirmed', charge_id = @charge WHERE id = @id AND status = 'pending'"))
        {
            confirm.Parameters.AddWithValue("id", id);
            confirm.Parameters.AddWithValue("charge", chargeId);
            if (await confirm.ExecuteNonQueryAsync() == 1)
                return;
        }

        // Someone else finished it first. If they recorded a decline, this charge has to be refunded.
        await using var flag = db.CreateCommand(
            "UPDATE bookings SET verify_after = now() WHERE id = @id AND status = 'declined'");
        flag.Parameters.AddWithValue("id", id);
        await flag.ExecuteNonQueryAsync();
    }

    /// <summary>
    /// Records a decline and frees the seat. If there were earlier attempts, one of them may still be
    /// under way at the provider, so the booking is checked for a stray charge later.
    /// </summary>
    public async Task DeclineAsync(Booking booking)
    {
        await using var command = db.CreateCommand("""
            WITH declined AS (
                UPDATE bookings
                SET status = 'declined',
                    verify_after = CASE WHEN attempts > 1 THEN now() + interval '2 minutes' END
                WHERE id = @id AND status = 'pending' AND lease_token = @token
                RETURNING event_id
            )
            UPDATE events SET seats_held = seats_held - 1 FROM declined WHERE events.id = declined.event_id
            """);
        command.Parameters.AddWithValue("id", booking.Id);
        command.Parameters.AddWithValue("token", booking.LeaseToken!.Value);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>Claims a declined booking that is due for a stray-charge check, for one minute.</summary>
    public async Task<Booking?> TryClaimVerificationAsync()
    {
        await using var command = db.CreateCommand($"""
            UPDATE bookings SET verify_after = now() + interval '1 minute'
            WHERE id = (SELECT id FROM bookings
                        WHERE verify_after <= now() AND status = 'declined'
                        ORDER BY verify_after
                        LIMIT 1
                        FOR UPDATE SKIP LOCKED)
            RETURNING {Columns}
            """);
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync() ? Read(reader) : null;
    }

    public async Task CompleteVerificationAsync(Guid id)
    {
        await using var command = db.CreateCommand("UPDATE bookings SET verify_after = NULL WHERE id = @id");
        command.Parameters.AddWithValue("id", id);
        await command.ExecuteNonQueryAsync();
    }

    private static Booking Read(NpgsqlDataReader reader) => new(
        reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2),
        reader.GetInt64(3), reader.GetString(4), reader.GetInt32(5));
}
