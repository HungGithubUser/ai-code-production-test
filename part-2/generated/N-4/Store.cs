using Npgsql;

namespace BookingService;

public static class BookingStatus
{
    /// <summary>Holds a seat; the payment outcome is not yet known.</summary>
    public const string Pending = "pending";

    /// <summary>Holds a seat; paid.</summary>
    public const string Confirmed = "confirmed";

    // The statuses below hold no seat. They are kept so that a repeated key gets the same answer.
    public const string Declined = "declined";
    public const string SoldOut = "sold_out";
    public const string NotFound = "not_found";
    public const string Invalid = "invalid";
}

public sealed record Booking(
    string Key,
    Guid BookingId,
    Guid? EventId,
    string? CustomerId,
    long? AmountCents,
    string Status);

public sealed record Event(Guid EventId, string Name, int Capacity, long PriceCents, long SeatsBooked);

/// <param name="Claimed">A new pending booking that the caller now has to charge.</param>
/// <param name="SeatsHeld">
/// Nothing was stored: every remaining seat is held by a payment that is still in progress.
/// </param>
public sealed record Reservation(Booking? Claimed = null, bool SeatsHeld = false);

public sealed class Store(NpgsqlDataSource db)
{
    private const string BookingColumns =
        "idempotency_key, booking_id, event_id, customer_id, amount_cents, status";

    // While locked_until is in the future, one request (on either instance) owns the payment attempt.
    // It must be longer than the payment provider timeout.
    private const string Lease = "interval '30 seconds'";

    public async Task InitializeAsync()
    {
        await using var connection = await db.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();

        // Both instances may start at the same time; the advisory lock serialises schema creation.
        await using var command = Command(connection, """
            SELECT pg_advisory_xact_lock(727274001);

            CREATE TABLE IF NOT EXISTS events (
                event_id    uuid    PRIMARY KEY,
                name        text    NOT NULL,
                capacity    integer NOT NULL CHECK (capacity >= 0),
                price_cents bigint  NOT NULL CHECK (price_cents > 0)
            );

            CREATE TABLE IF NOT EXISTS bookings (
                idempotency_key text        PRIMARY KEY,
                booking_id      uuid        NOT NULL UNIQUE,
                event_id        uuid        NULL,
                customer_id     text        NULL,
                amount_cents    bigint      NULL,
                status          text        NOT NULL CHECK (status IN
                    ('pending', 'confirmed', 'declined', 'sold_out', 'not_found', 'invalid')),
                charge_id       text        NULL,
                locked_until    timestamptz NOT NULL DEFAULT now(),
                created_at      timestamptz NOT NULL DEFAULT now()
            );

            CREATE INDEX IF NOT EXISTS bookings_event_status ON bookings (event_id, status);
            CREATE INDEX IF NOT EXISTS bookings_pending ON bookings (locked_until) WHERE status = 'pending';
            """);
        await command.ExecuteNonQueryAsync();
        await transaction.CommitAsync();
    }

    public async Task<Guid> CreateEventAsync(string name, int capacity, long priceCents)
    {
        var eventId = Guid.NewGuid();
        await ExecuteAsync(
            "INSERT INTO events (event_id, name, capacity, price_cents) VALUES ($1, $2, $3, $4)",
            eventId, name, capacity, priceCents);
        return eventId;
    }

    public async Task<Event?> FindEventAsync(Guid eventId)
    {
        await using var connection = await db.OpenConnectionAsync();
        await using var command = Command(connection, """
            SELECT e.name, e.capacity, e.price_cents,
                   (SELECT count(*) FROM bookings b WHERE b.event_id = e.event_id AND b.status = 'confirmed')
            FROM events e
            WHERE e.event_id = $1
            """, eventId);
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync()
            ? new Event(eventId, reader.GetString(0), reader.GetInt32(1), reader.GetInt64(2), reader.GetInt64(3))
            : null;
    }

    public async Task<Booking?> FindBookingAsync(string key)
    {
        await using var connection = await db.OpenConnectionAsync();
        await using var command = Command(connection,
            $"SELECT {BookingColumns} FROM bookings WHERE idempotency_key = $1", key);
        return await ReadBookingAsync(command);
    }

    /// <summary>Stores a final answer that holds no seat. Does nothing if the key is already in use.</summary>
    public Task RecordRejectionAsync(string key, Guid? eventId, string? customerId, string status) =>
        ExecuteAsync("""
            INSERT INTO bookings (idempotency_key, booking_id, event_id, customer_id, status)
            VALUES ($1, $2, $3, $4, $5)
            ON CONFLICT (idempotency_key) DO NOTHING
            """, key, Guid.NewGuid(), eventId, customerId, status);

    /// <summary>
    /// Takes a seat for a new key, or records why that is impossible. The lock on the event row
    /// makes counting and inserting atomic across both instances.
    /// </summary>
    public async Task<Reservation> ReserveAsync(string key, Guid eventId, string customerId)
    {
        await using var connection = await db.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();

        int capacity;
        long priceCents;
        await using (var command = Command(connection,
            "SELECT capacity, price_cents FROM events WHERE event_id = $1 FOR UPDATE", eventId))
        await using (var reader = await command.ExecuteReaderAsync())
        {
            if (!await reader.ReadAsync())
            {
                await reader.CloseAsync();
                await transaction.RollbackAsync();
                await RecordRejectionAsync(key, eventId, customerId, BookingStatus.NotFound);
                return new Reservation();
            }

            capacity = reader.GetInt32(0);
            priceCents = reader.GetInt64(1);
        }

        long confirmed;
        long pending;
        await using (var command = Command(connection, """
            SELECT count(*) FILTER (WHERE status = 'confirmed'),
                   count(*) FILTER (WHERE status = 'pending')
            FROM bookings
            WHERE event_id = $1
            """, eventId))
        await using (var reader = await command.ExecuteReaderAsync())
        {
            await reader.ReadAsync();
            confirmed = reader.GetInt64(0);
            pending = reader.GetInt64(1);
        }

        // A held seat may still be freed by a decline, so it is too early to answer "sold out".
        if (confirmed < capacity && confirmed + pending >= capacity)
        {
            return new Reservation(SeatsHeld: true);
        }

        var status = confirmed >= capacity ? BookingStatus.SoldOut : BookingStatus.Pending;
        var booking = new Booking(key, Guid.NewGuid(), eventId, customerId, priceCents, status);

        int inserted;
        await using (var command = Command(connection, $"""
            INSERT INTO bookings ({BookingColumns}, locked_until)
            VALUES ($1, $2, $3, $4, $5, $6, clock_timestamp() + {Lease})
            ON CONFLICT (idempotency_key) DO NOTHING
            """, key, booking.BookingId, eventId, customerId, priceCents, status))
        {
            inserted = await command.ExecuteNonQueryAsync();
        }

        await transaction.CommitAsync();

        return inserted == 1 && status == BookingStatus.Pending
            ? new Reservation(Claimed: booking)
            : new Reservation();
    }

    /// <summary>Takes over a pending booking that nobody is working on.</summary>
    public async Task<Booking?> TryClaimAsync(string key)
    {
        await using var connection = await db.OpenConnectionAsync();
        await using var command = Command(connection, $"""
            UPDATE bookings SET locked_until = clock_timestamp() + {Lease}
            WHERE idempotency_key = $1 AND status = 'pending' AND locked_until <= clock_timestamp()
            RETURNING {BookingColumns}
            """, key);
        return await ReadBookingAsync(command);
    }

    public Task CompleteAsync(Guid bookingId, string status, string? chargeId) =>
        ExecuteAsync(
            "UPDATE bookings SET status = $2, charge_id = $3 WHERE booking_id = $1 AND status = 'pending'",
            bookingId, status, chargeId);

    /// <summary>Gives up the lease after an attempt with an unknown outcome. The seat stays held.</summary>
    public Task ReleaseAsync(Guid bookingId) =>
        ExecuteAsync(
            "UPDATE bookings SET locked_until = clock_timestamp() WHERE booking_id = $1 AND status = 'pending'",
            bookingId);

    /// <summary>Pending bookings that no request has worked on for a while.</summary>
    public async Task<List<string>> FindAbandonedKeysAsync()
    {
        await using var connection = await db.OpenConnectionAsync();
        await using var command = Command(connection, """
            SELECT idempotency_key FROM bookings
            WHERE status = 'pending' AND locked_until < clock_timestamp() - interval '15 seconds'
            ORDER BY locked_until
            LIMIT 20
            """);
        await using var reader = await command.ExecuteReaderAsync();
        var keys = new List<string>();
        while (await reader.ReadAsync())
        {
            keys.Add(reader.GetString(0));
        }

        return keys;
    }

    private async Task ExecuteAsync(string sql, params object?[] values)
    {
        await using var connection = await db.OpenConnectionAsync();
        await using var command = Command(connection, sql, values);
        await command.ExecuteNonQueryAsync();
    }

    private static NpgsqlCommand Command(NpgsqlConnection connection, string sql, params object?[] values)
    {
        var command = new NpgsqlCommand(sql, connection);
        foreach (var value in values)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = value ?? DBNull.Value });
        }

        return command;
    }

    private static async Task<Booking?> ReadBookingAsync(NpgsqlCommand command)
    {
        await using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync())
        {
            return null;
        }

        return new Booking(
            reader.GetString(0),
            reader.GetGuid(1),
            reader.IsDBNull(2) ? null : reader.GetGuid(2),
            reader.IsDBNull(3) ? null : reader.GetString(3),
            reader.IsDBNull(4) ? null : reader.GetInt64(4),
            reader.GetString(5));
    }
}
