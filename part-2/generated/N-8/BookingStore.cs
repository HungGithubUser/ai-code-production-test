using Npgsql;

namespace BookingService;

/// <summary>
/// pending: holds a seat while the payment outcome is not yet known.
/// confirmed: paid, holds a seat.
/// declined / sold_out: final, holds no seat. Kept so that a repeated Idempotency-Key gets the same answer.
/// </summary>
public static class BookingStatus
{
    public const string Pending = "pending";
    public const string Confirmed = "confirmed";
    public const string Declined = "declined";
    public const string SoldOut = "sold_out";
}

public record Booking(Guid Id, Guid EventId, string CustomerId, long AmountCents, string Status);

public record EventDetails(string EventId, string Name, int Capacity, long PriceCents, long SeatsBooked);

public class BookingStore(NpgsqlDataSource db)
{
    /// <summary>How long one caller has the exclusive right to charge a booking. Must exceed the payment timeout.</summary>
    private const int LeaseSeconds = 30;

    private const string SelectBooking = "SELECT id, event_id, customer_id, amount_cents, status FROM bookings";

    public async Task InitializeAsync()
    {
        await using var connection = await db.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();

        // Both instances may start at the same time; the lock makes them create the schema one after the other.
        await using var command = new NpgsqlCommand(
            """
            SELECT pg_advisory_xact_lock(727001);

            CREATE TABLE IF NOT EXISTS events (
                id          uuid    PRIMARY KEY,
                name        text    NOT NULL,
                capacity    integer NOT NULL CHECK (capacity >= 0),
                price_cents bigint  NOT NULL CHECK (price_cents >= 0)
            );

            CREATE TABLE IF NOT EXISTS bookings (
                id              uuid        PRIMARY KEY,
                idempotency_key text        NOT NULL UNIQUE,
                event_id        uuid        NOT NULL REFERENCES events (id),
                customer_id     text        NOT NULL,
                amount_cents    bigint      NOT NULL,
                status          text        NOT NULL CHECK (status IN ('pending', 'confirmed', 'declined', 'sold_out')),
                lease_token     uuid,
                lease_until     timestamptz,
                last_attempt_at timestamptz NOT NULL DEFAULT clock_timestamp()
            );

            CREATE INDEX IF NOT EXISTS bookings_event_status ON bookings (event_id, status);
            CREATE INDEX IF NOT EXISTS bookings_pending ON bookings (last_attempt_at) WHERE status = 'pending';
            """, connection, transaction);

        await command.ExecuteNonQueryAsync();
        await transaction.CommitAsync();
    }

    public async Task<Guid> CreateEventAsync(string name, int capacity, long priceCents)
    {
        var id = Guid.NewGuid();
        await using var command = db.CreateCommand(
            "INSERT INTO events (id, name, capacity, price_cents) VALUES ($1, $2, $3, $4)");
        command.Parameters.Add(new() { Value = id });
        command.Parameters.Add(new() { Value = name });
        command.Parameters.Add(new() { Value = capacity });
        command.Parameters.Add(new() { Value = priceCents });
        await command.ExecuteNonQueryAsync();
        return id;
    }

    public async Task<EventDetails?> GetEventAsync(Guid id)
    {
        await using var command = db.CreateCommand(
            """
            SELECT name, capacity, price_cents,
                   (SELECT count(*) FROM bookings WHERE event_id = events.id AND status = 'confirmed')
            FROM events WHERE id = $1
            """);
        command.Parameters.Add(new() { Value = id });
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync()
            ? new EventDetails(id.ToString(), reader.GetString(0), reader.GetInt32(1), reader.GetInt64(2), reader.GetInt64(3))
            : null;
    }

    /// <summary>
    /// Records the first request with this key: a pending booking if a seat is free, otherwise sold_out.
    /// Returns the booking stored under the key, or null if the event does not exist.
    /// </summary>
    public async Task<Booking?> ReserveAsync(Guid eventId, string idempotencyKey, string customerId)
    {
        await using (var connection = await db.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            // The row lock serialises all reservations for one event, across both instances.
            int capacity;
            long priceCents;
            await using (var select = new NpgsqlCommand(
                "SELECT capacity, price_cents FROM events WHERE id = $1 FOR UPDATE", connection, transaction))
            {
                select.Parameters.Add(new() { Value = eventId });
                await using var reader = await select.ExecuteReaderAsync();
                if (!await reader.ReadAsync())
                    return null;
                capacity = reader.GetInt32(0);
                priceCents = reader.GetInt64(1);
            }

            await using var count = new NpgsqlCommand(
                "SELECT count(*) FROM bookings WHERE event_id = $1 AND status IN ('pending', 'confirmed')",
                connection, transaction);
            count.Parameters.Add(new() { Value = eventId });
            var seatsTaken = (long)(await count.ExecuteScalarAsync())!;

            await using var insert = new NpgsqlCommand(
                """
                INSERT INTO bookings (id, idempotency_key, event_id, customer_id, amount_cents, status)
                VALUES ($1, $2, $3, $4, $5, $6)
                ON CONFLICT (idempotency_key) DO NOTHING
                """, connection, transaction);
            insert.Parameters.Add(new() { Value = Guid.NewGuid() });
            insert.Parameters.Add(new() { Value = idempotencyKey });
            insert.Parameters.Add(new() { Value = eventId });
            insert.Parameters.Add(new() { Value = customerId });
            insert.Parameters.Add(new() { Value = priceCents });
            insert.Parameters.Add(new() { Value = seatsTaken < capacity ? BookingStatus.Pending : BookingStatus.SoldOut });
            await insert.ExecuteNonQueryAsync();

            await transaction.CommitAsync();
        }

        return await FindByKeyAsync(idempotencyKey);
    }

    public Task<Booking?> FindByKeyAsync(string idempotencyKey) =>
        FindAsync($"{SelectBooking} WHERE idempotency_key = $1", idempotencyKey);

    public Task<Booking?> FindByIdAsync(Guid id) =>
        FindAsync($"{SelectBooking} WHERE id = $1", id);

    /// <summary>Pending bookings that nobody has tried to complete for a while.</summary>
    public async Task<List<Booking>> FindAbandonedAsync()
    {
        await using var command = db.CreateCommand(
            $"""
            {SelectBooking}
            WHERE status = 'pending'
              AND last_attempt_at < clock_timestamp() - interval '60 seconds'
              AND (lease_until IS NULL OR lease_until < clock_timestamp())
            ORDER BY last_attempt_at
            LIMIT 20
            """);
        await using var reader = await command.ExecuteReaderAsync();
        var bookings = new List<Booking>();
        while (await reader.ReadAsync())
            bookings.Add(Read(reader));
        return bookings;
    }

    public async Task<bool> TryClaimAsync(Guid bookingId, Guid leaseToken)
    {
        await using var command = db.CreateCommand(
            $"""
            UPDATE bookings
            SET lease_token = $2,
                lease_until = clock_timestamp() + interval '{LeaseSeconds} seconds',
                last_attempt_at = clock_timestamp()
            WHERE id = $1 AND status = 'pending' AND (lease_until IS NULL OR lease_until < clock_timestamp())
            """);
        command.Parameters.Add(new() { Value = bookingId });
        command.Parameters.Add(new() { Value = leaseToken });
        return await command.ExecuteNonQueryAsync() == 1;
    }

    public async Task ReleaseAsync(Guid bookingId, Guid leaseToken)
    {
        await using var command = db.CreateCommand(
            "UPDATE bookings SET lease_token = NULL, lease_until = NULL WHERE id = $1 AND lease_token = $2");
        command.Parameters.Add(new() { Value = bookingId });
        command.Parameters.Add(new() { Value = leaseToken });
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>Moves a pending booking to its final status. A final status never changes.</summary>
    public async Task CompleteAsync(Guid bookingId, string status)
    {
        await using var command = db.CreateCommand(
            "UPDATE bookings SET status = $2, lease_token = NULL, lease_until = NULL WHERE id = $1 AND status = 'pending'");
        command.Parameters.Add(new() { Value = bookingId });
        command.Parameters.Add(new() { Value = status });
        await command.ExecuteNonQueryAsync();
    }

    private async Task<Booking?> FindAsync(string sql, object value)
    {
        await using var command = db.CreateCommand(sql);
        command.Parameters.Add(new() { Value = value });
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync() ? Read(reader) : null;
    }

    private static Booking Read(NpgsqlDataReader reader) =>
        new(reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetInt64(3), reader.GetString(4));
}
