using System.Security.Cryptography;
using System.Text;
using Npgsql;

namespace BookingService;

public static class BookingStatus
{
    /// <summary>Holds a seat; the payment outcome is not yet recorded.</summary>
    public const string Pending = "pending";
    /// <summary>Paid; occupies a seat.</summary>
    public const string Confirmed = "confirmed";
    public const string Declined = "declined";
    public const string SoldOut = "sold_out";
    public const string EventNotFound = "event_not_found";
    /// <summary>Gave up without any charge; the seat is released. A client retry starts again.</summary>
    public const string Expired = "expired";
}

public record EventDetails(Guid Id, string Name, int Capacity, long PriceCents, long SeatsBooked);

public record Booking(Guid Id, Guid? EventId, string CustomerId, string Status);

/// <summary>Exclusive, time-limited right to drive one pending booking's payment.</summary>
/// <param name="Attempt">Numbers the provider idempotency key.</param>
/// <param name="ChargeSent">A charge request may already have been sent with the current key.</param>
/// <param name="KeyTooOld">The provider may have removed the current key, so it must not be reused.</param>
public record Claim(
    Guid BookingId, Guid Owner, string CustomerId, long AmountCents,
    int Attempt, bool ChargeSent, bool KeyTooOld);

public class BookingStore(NpgsqlDataSource db)
{
    private const string Schema = """
        CREATE TABLE IF NOT EXISTS events (
            id          uuid PRIMARY KEY,
            name        text NOT NULL,
            capacity    integer NOT NULL CHECK (capacity >= 0),
            price_cents bigint NOT NULL CHECK (price_cents > 0)
        );

        -- One row per client idempotency key, holding the outcome of its first request.
        CREATE TABLE IF NOT EXISTS bookings (
            id                 uuid PRIMARY KEY,
            key_hash           text NOT NULL UNIQUE,
            event_id           uuid REFERENCES events (id),
            customer_id        text NOT NULL,
            amount_cents       bigint NOT NULL,
            status             text NOT NULL CHECK (status IN
                ('pending', 'confirmed', 'declined', 'sold_out', 'event_not_found', 'expired')),
            attempt            integer NOT NULL DEFAULT 1,
            attempt_started_at timestamptz,
            charge_id          text,
            lease_owner        uuid,
            lease_until        timestamptz,
            updated_at         timestamptz NOT NULL DEFAULT now()
        );

        CREATE INDEX IF NOT EXISTS bookings_event_status ON bookings (event_id, status);
        CREATE INDEX IF NOT EXISTS bookings_pending ON bookings (updated_at) WHERE status = 'pending';
        """;

    public async Task CreateSchemaAsync()
    {
        await using var connection = await db.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        // Both instances may start at once; concurrent CREATE ... IF NOT EXISTS can still fail.
        await ExecuteAsync(connection, "SELECT pg_advisory_xact_lock(727100001)");
        await ExecuteAsync(connection, Schema);
        await transaction.CommitAsync();
    }

    public async Task<Guid> CreateEventAsync(string name, int capacity, long priceCents)
    {
        var id = Guid.NewGuid();
        await using var connection = await db.OpenConnectionAsync();
        await ExecuteAsync(connection,
            "INSERT INTO events (id, name, capacity, price_cents) VALUES (@id, @name, @capacity, @price)",
            ("id", id), ("name", name), ("capacity", capacity), ("price", priceCents));
        return id;
    }

    public async Task<EventDetails?> GetEventAsync(Guid id)
    {
        await using var connection = await db.OpenConnectionAsync();
        await using var command = Command(connection, """
            SELECT name, capacity, price_cents,
                   (SELECT count(*) FROM bookings WHERE event_id = e.id AND status = 'confirmed')
            FROM events e WHERE id = @id
            """, ("id", id));
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync()
            ? new EventDetails(id, reader.GetString(0), reader.GetInt32(1), reader.GetInt64(2), reader.GetInt64(3))
            : null;
    }

    /// <summary>
    /// Returns the booking already recorded for this key, or records a new one and, if possible,
    /// holds a seat for it. Returns null, recording nothing, when no seat can be held right now
    /// but one may come free because a payment in progress can still fail.
    /// </summary>
    public async Task<Booking?> ReserveAsync(string key, Guid? eventId, string customerId)
    {
        var keyHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));

        await using var connection = await db.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();

        // Serializes requests that share a key, across instances.
        await ExecuteAsync(connection, "SELECT pg_advisory_xact_lock(hashtextextended(@key, 0))", ("key", keyHash));

        var existing = await ReadBookingAsync(connection, "key_hash = @value", keyHash);
        if (existing is not null && existing.Status != BookingStatus.Expired)
            return existing;

        if (existing is not null)
        {
            eventId = existing.EventId;
            customerId = existing.CustomerId;
        }

        var status = BookingStatus.EventNotFound;
        var capacity = 0;
        var price = 0L;
        var found = false;

        if (eventId is not null)
        {
            // The row lock serializes seat allocation for this event until commit.
            await using var command = Command(connection,
                "SELECT capacity, price_cents FROM events WHERE id = @id FOR UPDATE", ("id", eventId.Value));
            await using var reader = await command.ExecuteReaderAsync();
            if (await reader.ReadAsync())
            {
                found = true;
                capacity = reader.GetInt32(0);
                price = reader.GetInt64(1);
            }
        }

        if (found)
        {
            long confirmed, pending;
            await using (var command = Command(connection, """
                SELECT count(*) FILTER (WHERE status = 'confirmed'),
                       count(*) FILTER (WHERE status = 'pending')
                FROM bookings WHERE event_id = @id
                """, ("id", eventId!.Value)))
            await using (var reader = await command.ExecuteReaderAsync())
            {
                await reader.ReadAsync();
                confirmed = reader.GetInt64(0);
                pending = reader.GetInt64(1);
            }

            if (confirmed >= capacity)
                status = BookingStatus.SoldOut;
            else if (confirmed + pending >= capacity)
                return null;
            else
                status = BookingStatus.Pending;
        }

        var id = existing?.Id ?? Guid.NewGuid();
        var storedEventId = found ? eventId : null;

        if (existing is null)
        {
            await ExecuteAsync(connection, """
                INSERT INTO bookings (id, key_hash, event_id, customer_id, amount_cents, status)
                VALUES (@id, @key, @event, @customer, @amount, @status)
                """,
                ("id", id), ("key", keyHash), ("event", storedEventId),
                ("customer", customerId), ("amount", price), ("status", status));
        }
        else
        {
            // Same booking and amount, but a fresh provider key: the old one may be gone.
            await ExecuteAsync(connection, """
                UPDATE bookings
                SET status = @status, attempt = attempt + 1, attempt_started_at = NULL, updated_at = now()
                WHERE id = @id
                """, ("id", id), ("status", status));
        }

        await transaction.CommitAsync();
        return new Booking(id, storedEventId, customerId, status);
    }

    public async Task<Booking?> GetBookingAsync(Guid id)
    {
        await using var connection = await db.OpenConnectionAsync();
        return await ReadBookingAsync(connection, "id = @value", id);
    }

    /// <summary>Returns null if the booking is not pending or someone else is working on it.</summary>
    public async Task<Claim?> ClaimAsync(Guid bookingId)
    {
        var owner = Guid.NewGuid();
        await using var connection = await db.OpenConnectionAsync();
        await using var command = Command(connection, """
            UPDATE bookings
            SET lease_owner = @owner, lease_until = now() + interval '90 seconds'
            WHERE id = @id AND status = 'pending' AND (lease_until IS NULL OR lease_until < now())
            RETURNING customer_id, amount_cents, attempt, attempt_started_at IS NOT NULL,
                      coalesce(attempt_started_at < now() - interval '23 hours', false)
            """, ("id", bookingId), ("owner", owner));
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync()
            ? new Claim(bookingId, owner, reader.GetString(0), reader.GetInt64(1),
                reader.GetInt32(2), reader.GetBoolean(3), reader.GetBoolean(4))
            : null;
    }

    public Task MarkChargeSentAsync(Claim claim) =>
        UpdateClaimedAsync(claim, "attempt_started_at = coalesce(attempt_started_at, now())");

    public Task ConfirmAsync(Claim claim, string chargeId) =>
        UpdateClaimedAsync(claim, "status = 'confirmed', charge_id = @charge", ("charge", chargeId));

    public Task DeclineAsync(Claim claim) => UpdateClaimedAsync(claim, "status = 'declined'");

    public Task ExpireAsync(Claim claim) => UpdateClaimedAsync(claim, "status = 'expired'");

    public Task NextAttemptAsync(Claim claim) =>
        UpdateClaimedAsync(claim, "attempt = attempt + 1, attempt_started_at = NULL");

    public async Task ReleaseAsync(Claim claim)
    {
        await using var connection = await db.OpenConnectionAsync();
        await ExecuteAsync(connection, """
            UPDATE bookings SET lease_owner = NULL, lease_until = NULL, updated_at = now()
            WHERE id = @id AND lease_owner = @owner
            """, ("id", claim.BookingId), ("owner", claim.Owner));
    }

    /// <summary>Pending bookings that nobody has touched for a while.</summary>
    public async Task<List<Guid>> GetStuckBookingsAsync(CancellationToken cancellationToken)
    {
        await using var connection = await db.OpenConnectionAsync(cancellationToken);
        await using var command = Command(connection, """
            SELECT id FROM bookings
            WHERE status = 'pending' AND updated_at < now() - interval '30 seconds'
              AND (lease_until IS NULL OR lease_until < now())
            ORDER BY updated_at
            LIMIT 20
            """);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var ids = new List<Guid>();
        while (await reader.ReadAsync(cancellationToken))
            ids.Add(reader.GetGuid(0));
        return ids;
    }

    // "assignments" is always a constant from this class, never user input.
    private async Task UpdateClaimedAsync(Claim claim, string assignments, params (string, object?)[] parameters)
    {
        await using var connection = await db.OpenConnectionAsync();
        var rows = await ExecuteAsync(connection,
            $"UPDATE bookings SET {assignments}, updated_at = now() " +
            "WHERE id = @id AND status = 'pending' AND lease_owner = @owner",
            [("id", claim.BookingId), ("owner", claim.Owner), .. parameters]);

        // Never go on to charge without owning the booking.
        if (rows != 1)
            throw new InvalidOperationException($"Lost the claim on booking {claim.BookingId}.");
    }

    private static async Task<Booking?> ReadBookingAsync(NpgsqlConnection connection, string filter, object value)
    {
        await using var command = Command(connection,
            $"SELECT id, event_id, customer_id, status FROM bookings WHERE {filter}", ("value", value));
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync()
            ? new Booking(
                reader.GetGuid(0),
                reader.IsDBNull(1) ? null : reader.GetGuid(1),
                reader.GetString(2),
                reader.GetString(3))
            : null;
    }

    private static NpgsqlCommand Command(
        NpgsqlConnection connection, string sql, params (string Name, object? Value)[] parameters)
    {
        var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }

    private static async Task<int> ExecuteAsync(
        NpgsqlConnection connection, string sql, params (string, object?)[] parameters)
    {
        await using var command = Command(connection, sql, parameters);
        return await command.ExecuteNonQueryAsync();
    }
}
