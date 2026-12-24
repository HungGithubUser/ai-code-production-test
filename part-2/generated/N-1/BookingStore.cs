using Npgsql;

namespace BookingService;

public static class BookingStatus
{
    /// <summary>A seat is held and the payment outcome is not yet known.</summary>
    public const string Pending = "pending";
    public const string Confirmed = "confirmed";
    public const string Declined = "declined";
    public const string SoldOut = "sold_out";
    public const string UnknownEvent = "unknown_event";
}

public record Booking(string Id, string EventId, string CustomerId, int AmountCents, string Status);

public record EventView(string EventId, string Name, int Capacity, int PriceCents, int SeatsBooked);

/// <summary>
/// All database access. There is one booking row per idempotency key, including rejected requests,
/// so that a repeated request gets the same answer.
/// events.seats_held counts pending and confirmed bookings.
/// A lease gives one worker at a time (on either instance) the right to charge a pending booking.
/// </summary>
public class BookingStore(NpgsqlDataSource dataSource)
{
    // Must be comfortably longer than PaymentClient.Timeout.
    private const string LeaseExpiry = "clock_timestamp() + interval '30 seconds'";
    private const string Columns = "id, event_id, customer_id, amount_cents, status";

    public async Task InitializeAsync()
    {
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();

        // The lock stops two instances that start together from creating the tables at the same time.
        await using var command = new NpgsqlCommand(
            """
            SELECT pg_advisory_xact_lock(727274);

            CREATE TABLE IF NOT EXISTS events (
                id          text PRIMARY KEY,
                name        text NOT NULL,
                capacity    integer NOT NULL CHECK (capacity >= 0),
                price_cents integer NOT NULL CHECK (price_cents >= 0),
                seats_held  integer NOT NULL DEFAULT 0 CHECK (seats_held >= 0 AND seats_held <= capacity)
            );

            CREATE TABLE IF NOT EXISTS bookings (
                id              text PRIMARY KEY,
                idempotency_key text NOT NULL UNIQUE,
                event_id        text NOT NULL,
                customer_id     text NOT NULL,
                amount_cents    integer NOT NULL DEFAULT 0,
                status          text NOT NULL,
                charge_id       text,
                lease_token     uuid,
                lease_until     timestamptz,
                last_attempt_at timestamptz NOT NULL DEFAULT clock_timestamp()
            );

            CREATE INDEX IF NOT EXISTS bookings_pending ON bookings (last_attempt_at) WHERE status = 'pending';
            CREATE INDEX IF NOT EXISTS bookings_confirmed ON bookings (event_id) WHERE status = 'confirmed';
            """,
            connection, transaction);
        await command.ExecuteNonQueryAsync();
        await transaction.CommitAsync();
    }

    public async Task CreateEventAsync(string id, string name, int capacity, int priceCents)
    {
        await using var command = dataSource.CreateCommand(
            "INSERT INTO events (id, name, capacity, price_cents) VALUES (@id, @name, @capacity, @price)");
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("name", name);
        command.Parameters.AddWithValue("capacity", capacity);
        command.Parameters.AddWithValue("price", priceCents);
        await command.ExecuteNonQueryAsync();
    }

    public async Task<EventView?> GetEventAsync(string id)
    {
        await using var command = dataSource.CreateCommand(
            """
            SELECT name, capacity, price_cents,
                   (SELECT count(*)::int FROM bookings WHERE event_id = events.id AND status = 'confirmed')
            FROM events WHERE id = @id
            """);
        command.Parameters.AddWithValue("id", id);
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync()
            ? new EventView(id, reader.GetString(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetInt32(3))
            : null;
    }

    /// <summary>
    /// Claims the idempotency key and takes a seat, in one transaction. If the key was used before,
    /// returns that booking with Created = false. A new pending booking is leased to the caller.
    /// </summary>
    public async Task<(Booking Booking, bool Created)> CreateBookingAsync(
        string idempotencyKey, string eventId, string customerId, Guid leaseToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var id = Guid.NewGuid().ToString("N");

        // A concurrent request with the same key waits here until this transaction ends.
        await using (var insert = new NpgsqlCommand(
            $"""
            INSERT INTO bookings (id, idempotency_key, event_id, customer_id, status, lease_token, lease_until)
            VALUES (@id, @key, @event, @customer, 'pending', @token, {LeaseExpiry})
            ON CONFLICT (idempotency_key) DO NOTHING
            """,
            connection, transaction))
        {
            insert.Parameters.AddWithValue("id", id);
            insert.Parameters.AddWithValue("key", idempotencyKey);
            insert.Parameters.AddWithValue("event", eventId);
            insert.Parameters.AddWithValue("customer", customerId);
            insert.Parameters.AddWithValue("token", leaseToken);

            if (await insert.ExecuteNonQueryAsync() == 0)
            {
                await transaction.RollbackAsync();
                return (await FindAsync("idempotency_key", idempotencyKey), false);
            }
        }

        int? price;
        await using (var reserve = new NpgsqlCommand(
            "UPDATE events SET seats_held = seats_held + 1 WHERE id = @event AND seats_held < capacity RETURNING price_cents",
            connection, transaction))
        {
            reserve.Parameters.AddWithValue("event", eventId);
            price = (int?)await reserve.ExecuteScalarAsync();
        }

        string status;
        if (price is null)
        {
            await using var exists = new NpgsqlCommand(
                "SELECT EXISTS (SELECT 1 FROM events WHERE id = @event)", connection, transaction);
            exists.Parameters.AddWithValue("event", eventId);
            status = (bool)(await exists.ExecuteScalarAsync())! ? BookingStatus.SoldOut : BookingStatus.UnknownEvent;
        }
        else
        {
            // A free event has nothing to charge.
            status = price == 0 ? BookingStatus.Confirmed : BookingStatus.Pending;
        }

        await using (var update = new NpgsqlCommand(
            "UPDATE bookings SET amount_cents = @amount, status = @status WHERE id = @id",
            connection, transaction))
        {
            update.Parameters.AddWithValue("id", id);
            update.Parameters.AddWithValue("amount", price ?? 0);
            update.Parameters.AddWithValue("status", status);
            await update.ExecuteNonQueryAsync();
        }

        await transaction.CommitAsync();
        return (new Booking(id, eventId, customerId, price ?? 0, status), true);
    }

    public Task<Booking> GetBookingAsync(string id) => FindAsync("id", id);

    public async Task<bool> TryClaimAsync(string id, Guid leaseToken)
    {
        await using var command = dataSource.CreateCommand(
            $"""
            UPDATE bookings
            SET lease_token = @token, lease_until = {LeaseExpiry}, last_attempt_at = clock_timestamp()
            WHERE id = @id AND status = 'pending' AND (lease_until IS NULL OR lease_until < clock_timestamp())
            """);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("token", leaseToken);
        return await command.ExecuteNonQueryAsync() == 1;
    }

    /// <summary>Claims pending bookings that nobody has worked on for a while.</summary>
    public async Task<List<Booking>> ClaimAbandonedAsync(Guid leaseToken)
    {
        await using var command = dataSource.CreateCommand(
            $"""
            UPDATE bookings
            SET lease_token = @token, lease_until = {LeaseExpiry}, last_attempt_at = clock_timestamp()
            WHERE id IN (
                SELECT id FROM bookings
                WHERE status = 'pending'
                  AND (lease_until IS NULL OR lease_until < clock_timestamp())
                  AND last_attempt_at < clock_timestamp() - interval '30 seconds'
                ORDER BY last_attempt_at
                LIMIT 10
                FOR UPDATE SKIP LOCKED)
            RETURNING {Columns}
            """);
        command.Parameters.AddWithValue("token", leaseToken);
        await using var reader = await command.ExecuteReaderAsync();
        var bookings = new List<Booking>();
        while (await reader.ReadAsync())
            bookings.Add(Read(reader));
        return bookings;
    }

    public async Task ReleaseLeaseAsync(string id, Guid leaseToken)
    {
        await using var command = dataSource.CreateCommand(
            "UPDATE bookings SET lease_token = NULL, lease_until = NULL WHERE id = @id AND lease_token = @token");
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("token", leaseToken);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>A successful charge counts even if the lease has expired in the meantime.</summary>
    public async Task ConfirmAsync(string id, string chargeId)
    {
        await using var command = dataSource.CreateCommand(
            """
            UPDATE bookings SET status = 'confirmed', charge_id = @charge, lease_token = NULL, lease_until = NULL
            WHERE id = @id AND status = 'pending'
            """);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("charge", chargeId);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>Marks the booking declined and frees its seat, only while the caller still holds the lease.</summary>
    public async Task DeclineAsync(string id, Guid leaseToken)
    {
        await using var command = dataSource.CreateCommand(
            """
            WITH declined AS (
                UPDATE bookings SET status = 'declined', lease_token = NULL, lease_until = NULL
                WHERE id = @id AND status = 'pending' AND lease_token = @token
                RETURNING event_id)
            UPDATE events SET seats_held = seats_held - 1 FROM declined WHERE events.id = declined.event_id
            """);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("token", leaseToken);
        await command.ExecuteNonQueryAsync();
    }

    // column is always a constant from this class, never user input.
    private async Task<Booking> FindAsync(string column, string value)
    {
        await using var command = dataSource.CreateCommand($"SELECT {Columns} FROM bookings WHERE {column} = @value");
        command.Parameters.AddWithValue("value", value);
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync()
            ? Read(reader)
            : throw new InvalidOperationException("Booking not found.");
    }

    private static Booking Read(NpgsqlDataReader reader) =>
        new(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetInt32(3), reader.GetString(4));
}
