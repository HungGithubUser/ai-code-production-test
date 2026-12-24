using Npgsql;

namespace BookingService;

public static class BookingStatus
{
    // Holds a seat; the payment outcome is not known yet.
    public const string Pending = "pending";

    // Final results. A repeated Idempotency-Key gets the same one again.
    public const string Confirmed = "confirmed";
    public const string Declined = "declined";
    public const string SoldOut = "sold_out";
    public const string EventNotFound = "event_not_found";
    public const string Invalid = "invalid";
}

public record Booking(string BookingId, string EventId, string? CustomerId, string Status);

/// <summary>A pending booking that this process has leased in order to charge it.</summary>
public record Claim(string BookingId, string CustomerId, long AmountCents, int Attempt, bool ChargeSent);

public record EventView(string EventId, string Name, int Capacity, long PriceCents, int SeatsBooked);

public class Store(NpgsqlDataSource db)
{
    private const string Schema = """
        CREATE TABLE IF NOT EXISTS events (
            id          text PRIMARY KEY,
            name        text NOT NULL,
            capacity    integer NOT NULL CHECK (capacity >= 0),
            price_cents bigint NOT NULL CHECK (price_cents > 0)
        );

        -- One row per Idempotency-Key, including requests that did not result in a booking.
        CREATE TABLE IF NOT EXISTS bookings (
            idempotency_key text PRIMARY KEY,
            booking_id      text NOT NULL UNIQUE,
            event_id        text NOT NULL,
            customer_id     text,
            amount_cents    bigint,
            status          text NOT NULL,
            attempt         integer NOT NULL DEFAULT 1,
            charge_sent     boolean NOT NULL DEFAULT false,
            charge_id       text,
            lease_owner     uuid,
            lease_until     timestamptz,
            next_retry_at   timestamptz NOT NULL DEFAULT now() + interval '30 seconds'
        );

        CREATE INDEX IF NOT EXISTS bookings_event_status ON bookings (event_id, status);
        CREATE INDEX IF NOT EXISTS bookings_pending ON bookings (next_retry_at) WHERE status = 'pending';
        """;

    public async Task InitializeAsync()
    {
        await using var conn = await db.OpenConnectionAsync();
        await using var tx = await conn.BeginTransactionAsync();

        // Both instances may start at once; CREATE ... IF NOT EXISTS alone can race.
        await using (var lockCmd = new NpgsqlCommand("SELECT pg_advisory_xact_lock(727274)", conn, tx))
            await lockCmd.ExecuteNonQueryAsync();

        await using (var cmd = new NpgsqlCommand(Schema, conn, tx))
            await cmd.ExecuteNonQueryAsync();

        await tx.CommitAsync();
    }

    public async Task<string> CreateEventAsync(string name, int capacity, long priceCents)
    {
        var id = Guid.NewGuid().ToString("N");
        await using var cmd = db.CreateCommand(
            "INSERT INTO events (id, name, capacity, price_cents) VALUES (@id, @name, @capacity, @price)");
        cmd.With("id", id).With("name", name).With("capacity", capacity).With("price", priceCents);
        await cmd.ExecuteNonQueryAsync();
        return id;
    }

    public async Task<EventView?> GetEventAsync(string eventId)
    {
        await using var cmd = db.CreateCommand("""
            SELECT e.id, e.name, e.capacity, e.price_cents,
                   (SELECT count(*) FROM bookings b
                     WHERE b.event_id = e.id AND b.status = 'confirmed')::int
              FROM events e
             WHERE e.id = @id
            """);
        cmd.With("id", eventId);
        await using var reader = await cmd.ExecuteReaderAsync();
        if (!await reader.ReadAsync()) return null;
        return new EventView(reader.GetString(0), reader.GetString(1), reader.GetInt32(2),
            reader.GetInt64(3), reader.GetInt32(4));
    }

    /// <summary>
    /// Returns the booking already stored for this key, or stores a new one. A new booking is
    /// pending (and holds a seat) if the request is valid and a seat is free.
    /// </summary>
    public async Task<Booking> ReserveAsync(string key, string eventId, string? customerId)
    {
        if (await FindByKeyAsync(key) is { } existing) return existing;

        await using (var conn = await db.OpenConnectionAsync())
        await using (var tx = await conn.BeginTransactionAsync())
        {
            var status = BookingStatus.Invalid;
            long? amount = null;

            if (customerId is not null)
            {
                status = BookingStatus.EventNotFound;
                int? capacity = null;

                // The row lock serializes seat allocation for this event across both instances.
                await using (var cmd = new NpgsqlCommand(
                    "SELECT capacity, price_cents FROM events WHERE id = @id FOR UPDATE", conn, tx))
                {
                    cmd.With("id", eventId);
                    await using var reader = await cmd.ExecuteReaderAsync();
                    if (await reader.ReadAsync())
                    {
                        capacity = reader.GetInt32(0);
                        amount = reader.GetInt64(1);
                    }
                }

                if (capacity is not null)
                {
                    await using var count = new NpgsqlCommand(
                        "SELECT count(*) FROM bookings WHERE event_id = @id AND status IN ('pending', 'confirmed')",
                        conn, tx);
                    count.With("id", eventId);
                    var taken = (long)(await count.ExecuteScalarAsync())!;
                    status = taken < capacity ? BookingStatus.Pending : BookingStatus.SoldOut;
                }
            }

            await using (var insert = new NpgsqlCommand("""
                INSERT INTO bookings (idempotency_key, booking_id, event_id, customer_id, amount_cents, status)
                VALUES (@key, @bookingId, @eventId, @customerId, @amount, @status)
                ON CONFLICT (idempotency_key) DO NOTHING
                """, conn, tx))
            {
                insert.With("key", key).With("bookingId", Guid.NewGuid().ToString("N"))
                    .With("eventId", eventId).With("customerId", customerId)
                    .With("amount", amount).With("status", status);
                await insert.ExecuteNonQueryAsync();
            }

            await tx.CommitAsync();
        }

        // Either our row or the one a concurrent request with the same key inserted first.
        return await FindByKeyAsync(key)
            ?? throw new InvalidOperationException("Booking row missing after insert.");
    }

    private Task<Booking?> FindByKeyAsync(string key) => FindAsync("idempotency_key", key);

    public async Task<Booking> GetAsync(string bookingId) =>
        await FindAsync("booking_id", bookingId)
        ?? throw new InvalidOperationException($"Booking {bookingId} not found.");

    private async Task<Booking?> FindAsync(string column, string value)
    {
        await using var cmd = db.CreateCommand(
            $"SELECT booking_id, event_id, customer_id, status FROM bookings WHERE {column} = @value");
        cmd.With("value", value);
        await using var reader = await cmd.ExecuteReaderAsync();
        if (!await reader.ReadAsync()) return null;
        return new Booking(reader.GetString(0), reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetString(2), reader.GetString(3));
    }

    /// <summary>Takes exclusive, expiring ownership of a pending booking.</summary>
    public async Task<Claim?> TryClaimAsync(string bookingId, Guid owner)
    {
        await using var cmd = db.CreateCommand("""
            UPDATE bookings
               SET lease_owner = @owner, lease_until = now() + interval '60 seconds'
             WHERE booking_id = @id AND status = 'pending'
               AND (lease_until IS NULL OR lease_until < now())
            RETURNING booking_id, customer_id, amount_cents, attempt, charge_sent
            """);
        cmd.With("id", bookingId).With("owner", owner);
        await using var reader = await cmd.ExecuteReaderAsync();
        if (!await reader.ReadAsync()) return null;
        return new Claim(reader.GetString(0), reader.GetString(1), reader.GetInt64(2),
            reader.GetInt32(3), reader.GetBoolean(4));
    }

    public Task ReleaseAsync(string bookingId, Guid owner) => ExecuteAsync("""
        UPDATE bookings
           SET lease_owner = NULL, lease_until = NULL, next_retry_at = now() + interval '30 seconds'
         WHERE booking_id = @id AND lease_owner = @owner
        """, bookingId, ("owner", owner));

    public Task MarkChargeSentAsync(string bookingId) => ExecuteAsync(
        "UPDATE bookings SET charge_sent = true WHERE booking_id = @id", bookingId);

    public Task ConfirmAsync(string bookingId, string chargeId) => ExecuteAsync(
        "UPDATE bookings SET status = 'confirmed', charge_id = @chargeId WHERE booking_id = @id AND status = 'pending'",
        bookingId, ("chargeId", chargeId));

    public Task DeclineAsync(string bookingId) => ExecuteAsync(
        "UPDATE bookings SET status = 'declined' WHERE booking_id = @id AND status = 'pending'", bookingId);

    /// <summary>Moves on to a new provider Idempotency-Key.</summary>
    public Task NextAttemptAsync(string bookingId, int failedAttempt) => ExecuteAsync(
        "UPDATE bookings SET attempt = attempt + 1 WHERE booking_id = @id AND status = 'pending' AND attempt = @attempt",
        bookingId, ("attempt", failedAttempt));

    public async Task<List<string>> DueBookingsAsync(CancellationToken ct)
    {
        await using var cmd = db.CreateCommand("""
            SELECT booking_id FROM bookings
             WHERE status = 'pending' AND next_retry_at < now()
               AND (lease_until IS NULL OR lease_until < now())
             ORDER BY next_retry_at
             LIMIT 20
            """);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var ids = new List<string>();
        while (await reader.ReadAsync(ct)) ids.Add(reader.GetString(0));
        return ids;
    }

    private async Task ExecuteAsync(string sql, string bookingId, params (string Name, object Value)[] parameters)
    {
        await using var cmd = db.CreateCommand(sql);
        cmd.With("id", bookingId);
        foreach (var (name, value) in parameters) cmd.With(name, value);
        await cmd.ExecuteNonQueryAsync();
    }
}

internal static class NpgsqlCommandExtensions
{
    public static NpgsqlCommand With(this NpgsqlCommand cmd, string name, object? value)
    {
        cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return cmd;
    }
}
