using Npgsql;

namespace BookingService;

public static class BookingStatus
{
    public const string Pending = "pending";          // holds a seat, payment outcome not yet recorded
    public const string Confirmed = "confirmed";      // holds a seat, paid
    public const string Declined = "declined";
    public const string SoldOut = "sold_out";
    public const string EventNotFound = "event_not_found";
}

public record EventView(string EventId, string Name, int Capacity, long PriceCents, long SeatsBooked);

/// <summary>One row per idempotency key: the booking attempt and, once known, its final result.</summary>
public record Booking(string Id, string EventId, string CustomerId, long AmountCents, string Status, int Attempts);

public class Store(NpgsqlDataSource db)
{
    // Must comfortably exceed the two payment calls (lookup + charge) made under one lease.
    private const string Lease = "interval '30 seconds'";

    private const string Columns = "id, event_id, customer_id, amount_cents, status, attempts";

    public async Task InitializeAsync()
    {
        await using var connection = await db.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();

        // Both instances may start at once; CREATE ... IF NOT EXISTS alone can still collide.
        await using var command = new NpgsqlCommand("""
            SELECT pg_advisory_xact_lock(7234001);

            CREATE TABLE IF NOT EXISTS events (
                id          text PRIMARY KEY,
                name        text NOT NULL,
                capacity    integer NOT NULL CHECK (capacity >= 0),
                price_cents bigint NOT NULL CHECK (price_cents >= 0)
            );

            CREATE TABLE IF NOT EXISTS bookings (
                id              text PRIMARY KEY,
                idempotency_key text NOT NULL UNIQUE,
                event_id        text NOT NULL,
                customer_id     text NOT NULL,
                amount_cents    bigint NOT NULL,
                status          text NOT NULL,
                charge_id       text,
                attempts        integer NOT NULL,
                locked_by       uuid NOT NULL,
                locked_until    timestamptz NOT NULL
            );

            CREATE INDEX IF NOT EXISTS bookings_event ON bookings (event_id, status);
            CREATE INDEX IF NOT EXISTS bookings_pending ON bookings (locked_until) WHERE status = 'pending';
            """, connection, transaction);
        await command.ExecuteNonQueryAsync();
        await transaction.CommitAsync();
    }

    public async Task<string> CreateEventAsync(string name, int capacity, long priceCents)
    {
        var id = Guid.NewGuid().ToString("N");
        await using var command = db.CreateCommand(
            "INSERT INTO events (id, name, capacity, price_cents) VALUES ($1, $2, $3, $4)");
        command.Parameters.Add(new() { Value = id });
        command.Parameters.Add(new() { Value = name });
        command.Parameters.Add(new() { Value = capacity });
        command.Parameters.Add(new() { Value = priceCents });
        await command.ExecuteNonQueryAsync();
        return id;
    }

    public async Task<EventView?> GetEventAsync(string eventId)
    {
        await using var command = db.CreateCommand("""
            SELECT id, name, capacity, price_cents,
                   (SELECT count(*) FROM bookings WHERE event_id = events.id AND status = 'confirmed')
            FROM events WHERE id = $1
            """);
        command.Parameters.Add(new() { Value = eventId });
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync()
            ? new EventView(reader.GetString(0), reader.GetString(1), reader.GetInt32(2), reader.GetInt64(3), reader.GetInt64(4))
            : null;
    }

    /// <summary>
    /// Records a new idempotency key, reserving a seat if one is free. A pending result is
    /// leased to <paramref name="owner"/>. Created is false if the key already existed.
    /// </summary>
    public async Task<(Booking Booking, bool Created)> CreateBookingAsync(
        string key, string eventId, string customerId, Guid owner)
    {
        await using (var connection = await db.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            long? price = null;
            var capacity = 0;

            // The row lock serialises seat reservation for this event across all instances.
            await using (var lockEvent = new NpgsqlCommand(
                "SELECT capacity, price_cents FROM events WHERE id = $1 FOR UPDATE", connection, transaction))
            {
                lockEvent.Parameters.Add(new() { Value = eventId });
                await using var reader = await lockEvent.ExecuteReaderAsync();
                if (await reader.ReadAsync())
                {
                    capacity = reader.GetInt32(0);
                    price = reader.GetInt64(1);
                }
            }

            var status = BookingStatus.EventNotFound;
            if (price is not null)
            {
                await using var countHeld = new NpgsqlCommand(
                    "SELECT count(*) FROM bookings WHERE event_id = $1 AND status IN ('pending', 'confirmed')",
                    connection, transaction);
                countHeld.Parameters.Add(new() { Value = eventId });
                var held = (long)(await countHeld.ExecuteScalarAsync())!;
                status = held < capacity ? BookingStatus.Pending : BookingStatus.SoldOut;
            }

            Booking? created;
            await using (var insert = new NpgsqlCommand($"""
                INSERT INTO bookings (id, idempotency_key, event_id, customer_id, amount_cents, status,
                                      attempts, locked_by, locked_until)
                VALUES ($1, $2, $3, $4, $5, $6, 1, $7, now() + {Lease})
                ON CONFLICT (idempotency_key) DO NOTHING
                RETURNING {Columns}
                """, connection, transaction))
            {
                insert.Parameters.Add(new() { Value = Guid.NewGuid().ToString("N") });
                insert.Parameters.Add(new() { Value = key });
                insert.Parameters.Add(new() { Value = eventId });
                insert.Parameters.Add(new() { Value = customerId });
                insert.Parameters.Add(new() { Value = price ?? 0L });
                insert.Parameters.Add(new() { Value = status });
                insert.Parameters.Add(new() { Value = owner });
                created = await ReadBookingAsync(insert);
            }

            await transaction.CommitAsync();
            if (created is not null)
                return (created, true);
        }

        return ((await FindByKeyAsync(key))!, false);
    }

    public Task<Booking?> FindByKeyAsync(string key) =>
        QueryBookingAsync($"SELECT {Columns} FROM bookings WHERE idempotency_key = $1", key);

    public Task<Booking?> FindByIdAsync(string id) =>
        QueryBookingAsync($"SELECT {Columns} FROM bookings WHERE id = $1", id);

    /// <summary>Takes over a pending booking nobody is working on; null if that is not possible.</summary>
    public Task<Booking?> TryClaimAsync(string id, Guid owner) =>
        QueryBookingAsync($"""
            UPDATE bookings SET locked_by = $2, locked_until = now() + {Lease}, attempts = attempts + 1
            WHERE id = $1 AND status = 'pending' AND locked_until <= now()
            RETURNING {Columns}
            """, id, owner);

    public Task ReleaseAsync(string id, Guid owner) =>
        ExecuteAsync("UPDATE bookings SET locked_until = now() WHERE id = $1 AND locked_by = $2 AND status = 'pending'",
            id, owner);

    // A successful charge is a fact, so it is recorded even if the lease has since moved on.
    public Task ConfirmAsync(string id, string chargeId) =>
        ExecuteAsync("UPDATE bookings SET status = 'confirmed', charge_id = $2 WHERE id = $1 AND status = 'pending'",
            id, chargeId);

    // A decline only counts from the current lease holder: a stale one must not free the seat.
    public Task DeclineAsync(string id, Guid owner) =>
        ExecuteAsync("UPDATE bookings SET status = 'declined' WHERE id = $1 AND locked_by = $2 AND status = 'pending'",
            id, owner);

    public async Task<List<string>> FindAbandonedAsync()
    {
        await using var command = db.CreateCommand("""
            SELECT id FROM bookings
            WHERE status = 'pending' AND locked_until < now() - interval '5 seconds'
            ORDER BY locked_until LIMIT 20
            """);
        await using var reader = await command.ExecuteReaderAsync();
        var ids = new List<string>();
        while (await reader.ReadAsync())
            ids.Add(reader.GetString(0));
        return ids;
    }

    private async Task<Booking?> QueryBookingAsync(string sql, params object[] values)
    {
        await using var command = db.CreateCommand(sql);
        foreach (var value in values)
            command.Parameters.Add(new() { Value = value });
        return await ReadBookingAsync(command);
    }

    private async Task ExecuteAsync(string sql, params object[] values)
    {
        await using var command = db.CreateCommand(sql);
        foreach (var value in values)
            command.Parameters.Add(new() { Value = value });
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<Booking?> ReadBookingAsync(NpgsqlCommand command)
    {
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync()
            ? new Booking(reader.GetString(0), reader.GetString(1), reader.GetString(2),
                reader.GetInt64(3), reader.GetString(4), reader.GetInt32(5))
            : null;
    }
}
