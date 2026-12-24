using Npgsql;
using NpgsqlTypes;

namespace BookingService;

public enum BookingStatus { Pending, Confirmed, Declined, SoldOut, EventNotFound }

public record Booking(Guid Id, Guid? EventId, string CustomerId, BookingStatus Status);

public record EventDetails(Guid Id, string Name, int Capacity, long PriceCents, long SeatsBooked);

public record Claim(Guid BookingId, Guid Token, string CustomerId, long AmountCents);

/// <summary>All database access. Every state change is safe to run from several instances at once.</summary>
public class BookingStore(NpgsqlDataSource dataSource)
{
    // Must be comfortably longer than the payment provider timeout.
    private static readonly TimeSpan Lease = TimeSpan.FromSeconds(30);

    public async Task<Guid> CreateEventAsync(string name, int capacity, long priceCents)
    {
        var id = Guid.CreateVersion7();
        await using var command = dataSource.CreateCommand(
            "INSERT INTO events (id, name, capacity, price_cents) VALUES ($1, $2, $3, $4)");
        Add(command, id, name, capacity, priceCents);
        await command.ExecuteNonQueryAsync();
        return id;
    }

    public async Task<EventDetails?> GetEventAsync(Guid id)
    {
        await using var command = dataSource.CreateCommand("""
            SELECT name, capacity, price_cents,
                   (SELECT count(*) FROM bookings WHERE event_id = $1 AND status = 'confirmed')
            FROM events WHERE id = $1
            """);
        Add(command, id);
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync()
            ? new EventDetails(id, reader.GetString(0), reader.GetInt32(1), reader.GetInt64(2), reader.GetInt64(3))
            : null;
    }

    /// <summary>
    /// Records the idempotency key and, in the same transaction, holds a seat. Returns the id of the
    /// booking that owns the key, which is an earlier one if the key was used before.
    /// </summary>
    public async Task<Guid> ReserveAsync(string key, Guid? eventId, string customerId)
    {
        var id = Guid.CreateVersion7();
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();

        // A concurrent insert of the same key makes this wait until that transaction has finished.
        await using (var insert = new NpgsqlCommand("""
            INSERT INTO bookings (id, idempotency_key, event_id, customer_id, status, next_reconcile_at)
            VALUES ($1, $2, $3, $4, 'pending', now() + $5)
            ON CONFLICT (idempotency_key) DO NOTHING
            """, connection, transaction))
        {
            Add(insert, id, key);
            insert.Parameters.Add(new NpgsqlParameter
            {
                NpgsqlDbType = NpgsqlDbType.Uuid,
                Value = (object?)eventId ?? DBNull.Value
            });
            Add(insert, customerId, Lease);

            if (await insert.ExecuteNonQueryAsync() == 0)
            {
                await transaction.RollbackAsync();
                await using var existing = new NpgsqlCommand(
                    "SELECT id FROM bookings WHERE idempotency_key = $1", connection);
                Add(existing, key);
                return (Guid)(await existing.ExecuteScalarAsync())!;
            }
        }

        long? price = null;
        var eventExists = false;
        if (eventId is { } knownEventId)
        {
            // The row lock taken by this update serialises competing reservations for the event.
            await using var hold = new NpgsqlCommand(
                "UPDATE events SET seats_held = seats_held + 1 WHERE id = $1 AND seats_held < capacity RETURNING price_cents",
                connection, transaction);
            Add(hold, knownEventId);
            price = (long?)await hold.ExecuteScalarAsync();

            if (price is null)
            {
                await using var exists = new NpgsqlCommand("SELECT 1 FROM events WHERE id = $1", connection, transaction);
                Add(exists, knownEventId);
                eventExists = await exists.ExecuteScalarAsync() is not null;
            }
        }

        await using (var update = new NpgsqlCommand(
            "UPDATE bookings SET status = $2, amount_cents = $3 WHERE id = $1", connection, transaction))
        {
            var status = price is not null ? "pending" : eventExists ? "sold_out" : "event_not_found";
            Add(update, id, status, price ?? 0L);
            await update.ExecuteNonQueryAsync();
        }

        await transaction.CommitAsync();
        return id;
    }

    public async Task<Booking> GetBookingAsync(Guid id)
    {
        await using var command = dataSource.CreateCommand(
            "SELECT event_id, customer_id, status FROM bookings WHERE id = $1");
        Add(command, id);
        await using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync())
            throw new InvalidOperationException($"Booking {id} does not exist.");

        var status = reader.GetString(2) switch
        {
            "pending" => BookingStatus.Pending,
            "confirmed" => BookingStatus.Confirmed,
            "declined" => BookingStatus.Declined,
            "sold_out" => BookingStatus.SoldOut,
            "event_not_found" => BookingStatus.EventNotFound,
            var other => throw new InvalidOperationException($"Unknown booking status '{other}'.")
        };
        return new Booking(id, reader.IsDBNull(0) ? null : reader.GetGuid(0), reader.GetString(1), status);
    }

    /// <summary>
    /// Gives the caller the sole right to charge a pending booking for a limited time.
    /// Returns null if the booking is no longer pending or someone else is charging it.
    /// </summary>
    public async Task<Claim?> ClaimAsync(Guid id)
    {
        var token = Guid.NewGuid();
        await using var command = dataSource.CreateCommand("""
            UPDATE bookings
            SET lease_token = $2, lease_until = now() + $3, next_reconcile_at = now() + $3, attempts = attempts + 1
            WHERE id = $1 AND status = 'pending' AND (lease_until IS NULL OR lease_until < now())
            RETURNING customer_id, amount_cents
            """);
        Add(command, id, token, Lease);
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync()
            ? new Claim(id, token, reader.GetString(0), reader.GetInt64(1))
            : null;
    }

    public async Task ReleaseAsync(Claim claim)
    {
        await using var command = dataSource.CreateCommand(
            "UPDATE bookings SET lease_until = NULL WHERE id = $1 AND lease_token = $2");
        Add(command, claim.BookingId, claim.Token);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>
    /// A successful charge counts even if the lease has expired in the meantime. If the booking was
    /// declined by then, its seat is gone, so the charge is queued for a refund.
    /// </summary>
    public async Task ConfirmAsync(Claim claim)
    {
        await using var command = dataSource.CreateCommand("""
            UPDATE bookings
            SET status = CASE WHEN status = 'pending' THEN 'confirmed' ELSE status END,
                refund_check_at = CASE WHEN status = 'declined' THEN now() ELSE refund_check_at END
            WHERE id = $1
            """);
        Add(command, claim.BookingId);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>Marks the booking declined and frees its seat, atomically.</summary>
    public async Task DeclineAsync(Claim claim)
    {
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();

        // After more than one attempt, an earlier charge request with an unknown outcome could still
        // succeed at the provider, so look again later.
        await using var decline = new NpgsqlCommand("""
            UPDATE bookings
            SET status = 'declined',
                refund_check_at = CASE WHEN attempts > 1 THEN now() + interval '5 minutes' END
            WHERE id = $1 AND status = 'pending' AND lease_token = $2
            RETURNING event_id
            """, connection, transaction);
        Add(decline, claim.BookingId, claim.Token);

        if (await decline.ExecuteScalarAsync() is Guid eventId)
        {
            await using var free = new NpgsqlCommand(
                "UPDATE events SET seats_held = seats_held - 1 WHERE id = $1", connection, transaction);
            Add(free, eventId);
            await free.ExecuteNonQueryAsync();
        }

        await transaction.CommitAsync();
    }

    public Task<List<Guid>> GetStalePendingAsync() => GetIdsAsync("""
        SELECT id FROM bookings
        WHERE status = 'pending' AND next_reconcile_at <= now() AND (lease_until IS NULL OR lease_until < now())
        ORDER BY next_reconcile_at LIMIT 50
        """);

    public Task<List<Guid>> GetDueRefundChecksAsync() => GetIdsAsync(
        "SELECT id FROM bookings WHERE refund_check_at <= now() ORDER BY refund_check_at LIMIT 50");

    public async Task SetRefundCheckAsync(Guid id, TimeSpan? delay)
    {
        await using var command = dataSource.CreateCommand(
            "UPDATE bookings SET refund_check_at = now() + $2 WHERE id = $1");
        Add(command, id);
        command.Parameters.Add(new NpgsqlParameter
        {
            NpgsqlDbType = NpgsqlDbType.Interval,
            Value = (object?)delay ?? DBNull.Value
        });
        await command.ExecuteNonQueryAsync();
    }

    private async Task<List<Guid>> GetIdsAsync(string sql)
    {
        await using var command = dataSource.CreateCommand(sql);
        await using var reader = await command.ExecuteReaderAsync();
        var ids = new List<Guid>();
        while (await reader.ReadAsync())
            ids.Add(reader.GetGuid(0));
        return ids;
    }

    private static void Add(NpgsqlCommand command, params object[] values)
    {
        foreach (var value in values)
            command.Parameters.Add(new NpgsqlParameter { Value = value });
    }
}
