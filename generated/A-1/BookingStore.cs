using Npgsql;

namespace BookingService;

public static class BookingStatus
{
    /// <summary>Holds a seat; the payment outcome is not yet known.</summary>
    public const string Pending = "pending";
    public const string Confirmed = "confirmed";
    public const string Declined = "declined";
    public const string SoldOut = "sold_out";
}

public record EventDetails(Guid Id, string Name, int Capacity, long PriceCents, long SeatsBooked);

public record Booking(Guid Id, Guid EventId, string CustomerId, string Status);

/// <summary>The exclusive, time-limited right to settle the payment of one pending booking.</summary>
public record Claim(Guid BookingId, Guid Token, string CustomerId, long AmountCents, int Attempt);

public class BookingStore(NpgsqlDataSource db)
{
    // Must stay well above the time one settlement can take (two provider calls, see the HttpClient timeout).
    private const int LeaseSeconds = 60;

    public async Task InitializeAsync()
    {
        await using var connection = await db.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();

        // Both instances may start at once; the lock makes schema creation take turns.
        await using var command = new NpgsqlCommand(
            """
            SELECT pg_advisory_xact_lock(7263001);

            CREATE TABLE IF NOT EXISTS events (
                id          uuid PRIMARY KEY,
                name        text NOT NULL,
                capacity    integer NOT NULL CHECK (capacity >= 0),
                price_cents bigint NOT NULL CHECK (price_cents >= 0)
            );

            CREATE TABLE IF NOT EXISTS bookings (
                id              uuid PRIMARY KEY,
                event_id        uuid NOT NULL REFERENCES events (id),
                customer_id     text NOT NULL,
                idempotency_key text NOT NULL UNIQUE,
                amount_cents    bigint NOT NULL,
                status          text NOT NULL CHECK (status IN ('pending', 'confirmed', 'declined', 'sold_out')),
                charge_id       text,
                attempts        integer NOT NULL DEFAULT 0,
                lease_token     uuid,
                lease_until     timestamptz,
                updated_at      timestamptz NOT NULL DEFAULT now()
            );

            CREATE INDEX IF NOT EXISTS bookings_event_status ON bookings (event_id, status);
            CREATE INDEX IF NOT EXISTS bookings_pending ON bookings (updated_at) WHERE status = 'pending';
            """, connection, transaction);
        await command.ExecuteNonQueryAsync();
        await transaction.CommitAsync();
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

    public async Task<EventDetails?> GetEventAsync(Guid id)
    {
        await using var command = db.CreateCommand(
            """
            SELECT e.name, e.capacity, e.price_cents,
                   (SELECT count(*) FROM bookings b WHERE b.event_id = e.id AND b.status = 'confirmed')
            FROM events e WHERE e.id = @id
            """);
        command.Parameters.AddWithValue("id", id);
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync()
            ? new EventDetails(id, reader.GetString(0), reader.GetInt32(1), reader.GetInt64(2), reader.GetInt64(3))
            : null;
    }

    public Task<Booking?> FindByKeyAsync(string idempotencyKey) =>
        FindAsync("idempotency_key", idempotencyKey);

    public async Task<Booking> GetBookingAsync(Guid id) =>
        await FindAsync("id", id) ?? throw new InvalidOperationException($"Booking {id} does not exist.");

    private async Task<Booking?> FindAsync(string column, object value)
    {
        await using var command = db.CreateCommand(
            $"SELECT id, event_id, customer_id, status FROM bookings WHERE {column} = @value");
        command.Parameters.AddWithValue("value", value);
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync()
            ? new Booking(reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetString(3))
            : null;
    }

    /// <summary>
    /// Records the first request for a key: a pending booking holding a seat, or a sold-out result.
    /// Returns the existing booking if the key was already used, and null if the event does not exist.
    /// </summary>
    public async Task<Booking?> ReserveAsync(Guid eventId, string customerId, string idempotencyKey)
    {
        await using (var connection = await db.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            // The row lock serialises reservations for this event across both instances.
            await using var lockEvent = new NpgsqlCommand(
                "SELECT capacity, price_cents FROM events WHERE id = @id FOR NO KEY UPDATE", connection, transaction);
            lockEvent.Parameters.AddWithValue("id", eventId);

            int capacity;
            long price;
            await using (var reader = await lockEvent.ExecuteReaderAsync())
            {
                if (!await reader.ReadAsync()) return null;
                capacity = reader.GetInt32(0);
                price = reader.GetInt64(1);
            }

            // A separate statement, so that it sees everything committed before the lock was granted.
            await using var countSeats = new NpgsqlCommand(
                "SELECT count(*) FROM bookings WHERE event_id = @id AND status IN ('pending', 'confirmed')",
                connection, transaction);
            countSeats.Parameters.AddWithValue("id", eventId);
            var taken = (long)(await countSeats.ExecuteScalarAsync())!;

            var booking = new Booking(Guid.NewGuid(), eventId, customerId,
                taken < capacity ? BookingStatus.Pending : BookingStatus.SoldOut);

            await using var insert = new NpgsqlCommand(
                """
                INSERT INTO bookings (id, event_id, customer_id, idempotency_key, amount_cents, status)
                VALUES (@id, @event, @customer, @key, @amount, @status)
                ON CONFLICT (idempotency_key) DO NOTHING
                """, connection, transaction);
            insert.Parameters.AddWithValue("id", booking.Id);
            insert.Parameters.AddWithValue("event", eventId);
            insert.Parameters.AddWithValue("customer", customerId);
            insert.Parameters.AddWithValue("key", idempotencyKey);
            insert.Parameters.AddWithValue("amount", price);
            insert.Parameters.AddWithValue("status", booking.Status);

            if (await insert.ExecuteNonQueryAsync() == 1)
            {
                await transaction.CommitAsync();
                return booking;
            }
        }

        // Another request with the same key got there first.
        return await FindByKeyAsync(idempotencyKey);
    }

    public async Task<Claim?> TryClaimAsync(Guid bookingId)
    {
        var token = Guid.NewGuid();
        await using var command = db.CreateCommand(
            """
            UPDATE bookings
            SET lease_token = @token, lease_until = now() + make_interval(secs => @lease),
                attempts = attempts + 1, updated_at = now()
            WHERE id = @id AND status = 'pending' AND (lease_until IS NULL OR lease_until < now())
            RETURNING customer_id, amount_cents, attempts
            """);
        command.Parameters.AddWithValue("id", bookingId);
        command.Parameters.AddWithValue("token", token);
        command.Parameters.AddWithValue("lease", (double)LeaseSeconds);
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync()
            ? new Claim(bookingId, token, reader.GetString(0), reader.GetInt64(1), reader.GetInt32(2))
            : null;
    }

    /// <summary>Stores the final outcome of a pending booking. A final outcome never changes afterwards.</summary>
    public async Task SettleAsync(Guid bookingId, string status, string? chargeId)
    {
        await using var command = db.CreateCommand(
            """
            UPDATE bookings
            SET status = @status, charge_id = @charge, lease_token = NULL, lease_until = NULL, updated_at = now()
            WHERE id = @id AND status = 'pending'
            """);
        command.Parameters.AddWithValue("id", bookingId);
        command.Parameters.AddWithValue("status", status);
        command.Parameters.AddWithValue("charge", (object?)chargeId ?? DBNull.Value);
        await command.ExecuteNonQueryAsync();
    }

    public async Task ReleaseAsync(Claim claim)
    {
        await using var command = db.CreateCommand(
            """
            UPDATE bookings SET lease_token = NULL, lease_until = NULL, updated_at = now()
            WHERE id = @id AND lease_token = @token
            """);
        command.Parameters.AddWithValue("id", claim.BookingId);
        command.Parameters.AddWithValue("token", claim.Token);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>Pending bookings that nobody has worked on for a while.</summary>
    public async Task<List<Guid>> FindStalePendingAsync()
    {
        await using var command = db.CreateCommand(
            """
            SELECT id FROM bookings
            WHERE status = 'pending' AND updated_at < now() - interval '30 seconds'
              AND (lease_until IS NULL OR lease_until < now())
            ORDER BY updated_at
            LIMIT 20
            """);
        await using var reader = await command.ExecuteReaderAsync();
        var ids = new List<Guid>();
        while (await reader.ReadAsync()) ids.Add(reader.GetGuid(0));
        return ids;
    }
}
