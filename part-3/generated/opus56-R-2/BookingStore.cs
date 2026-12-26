using Npgsql;

namespace BookingService;

public sealed record EventView(Guid EventId, string Name, int Capacity, long PriceCents, long SeatsBooked);

public sealed record Booking(Guid Id, Guid EventId, string CustomerId, string Status);

/// <summary>
/// A pending booking that this process holds the lease on.
/// Resumed: an earlier run may already have sent the charge of this attempt.
/// AttemptIsOld: the attempt started so long ago that no request of it can still be under way.
/// </summary>
public sealed record BookingWork(
    Guid BookingId,
    Guid LeaseToken,
    string CustomerId,
    long AmountCents,
    int Attempt,
    bool Resumed,
    bool AttemptIsOld);

public static class BookingStatus
{
    /// <summary>Holds a seat; the payment result is not known yet.</summary>
    public const string Pending = "pending";

    /// <summary>Holds a seat; paid. Final.</summary>
    public const string Confirmed = "confirmed";

    /// <summary>No seat, no charge. Final.</summary>
    public const string Declined = "declined";

    /// <summary>No seat, no charge. Final.</summary>
    public const string SoldOut = "sold_out";

    /// <summary>
    /// The provider failed without charging. No seat, no charge; a client retry
    /// starts a new attempt on the same booking.
    /// </summary>
    public const string Released = "released";
}

public sealed class BookingStore(NpgsqlDataSource db)
{
    // The lease must outlast PaymentClient.SettleBudget plus the database work around it.
    private const string LeaseEnd = "now() + interval '45 seconds'";

    private const string WorkColumns =
        "b.id, b.lease_token, b.customer_id, b.amount_cents, b.attempt, " +
        "b.attempt_started_at < now() - interval '15 minutes'";

    public async Task CreateSchemaAsync()
    {
        await using var connection = await db.OpenConnectionAsync();
        await using var tx = await connection.BeginTransactionAsync();

        // Both instances may start at the same moment; CREATE IF NOT EXISTS alone is not safe then.
        await using (var guard = new NpgsqlCommand("SELECT pg_advisory_xact_lock(7203114501)", connection, tx))
            await guard.ExecuteNonQueryAsync();

        // seats_held counts pending and confirmed bookings, so a seat is taken before the customer is charged.
        const string schema = """
            CREATE TABLE IF NOT EXISTS events (
                id          uuid    PRIMARY KEY,
                name        text    NOT NULL,
                capacity    integer NOT NULL,
                price_cents bigint  NOT NULL,
                seats_held  integer NOT NULL DEFAULT 0,
                CHECK (seats_held BETWEEN 0 AND capacity)
            );

            CREATE TABLE IF NOT EXISTS bookings (
                id                 uuid        PRIMARY KEY,
                idempotency_key    text        NOT NULL UNIQUE,
                event_id           uuid        NOT NULL REFERENCES events (id),
                customer_id        text        NOT NULL,
                amount_cents       bigint      NOT NULL,
                status             text        NOT NULL
                    CHECK (status IN ('pending', 'confirmed', 'declined', 'sold_out', 'released')),
                attempt            integer     NOT NULL DEFAULT 1,
                attempt_started_at timestamptz NOT NULL DEFAULT now(),
                lease_token        uuid        NOT NULL,
                leased_until       timestamptz NOT NULL,
                charge_id          text,
                created_at         timestamptz NOT NULL DEFAULT now()
            );

            CREATE INDEX IF NOT EXISTS bookings_confirmed ON bookings (event_id) WHERE status = 'confirmed';
            CREATE INDEX IF NOT EXISTS bookings_pending ON bookings (leased_until) WHERE status = 'pending';
            """;
        await using (var create = new NpgsqlCommand(schema, connection, tx))
            await create.ExecuteNonQueryAsync();

        await tx.CommitAsync();
    }

    public async Task<Guid> CreateEventAsync(string name, int capacity, long priceCents)
    {
        var id = Guid.NewGuid();
        await using var command = Command(
            "INSERT INTO events (id, name, capacity, price_cents) VALUES ($1, $2, $3, $4)",
            id, name, capacity, priceCents);
        await command.ExecuteNonQueryAsync();
        return id;
    }

    public async Task<EventView?> GetEventAsync(Guid id)
    {
        await using var command = Command(
            """
            SELECT e.id, e.name, e.capacity, e.price_cents,
                   (SELECT count(*) FROM bookings b WHERE b.event_id = e.id AND b.status = 'confirmed')
            FROM events e
            WHERE e.id = $1
            """, id);
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync()
            ? new EventView(reader.GetGuid(0), reader.GetString(1), reader.GetInt32(2), reader.GetInt64(3), reader.GetInt64(4))
            : null;
    }

    public async Task<Booking?> FindByKeyAsync(string idempotencyKey)
    {
        await using var command = Command(
            "SELECT id, event_id, customer_id, status FROM bookings WHERE idempotency_key = $1", idempotencyKey);
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync()
            ? new Booking(reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetString(3))
            : null;
    }

    /// <summary>
    /// Records the first use of a key and takes a seat for it. Work is null when there is nothing
    /// to pay for: the event is sold out (recorded), or another request used the key first.
    /// </summary>
    public async Task<(bool EventExists, BookingWork? Work)> ReserveAsync(
        Guid eventId, string idempotencyKey, string customerId)
    {
        await using var connection = await db.OpenConnectionAsync();
        await using var tx = await connection.BeginTransactionAsync();

        long priceCents;
        await using (var price = Command("SELECT price_cents FROM events WHERE id = $1", connection, tx, eventId))
        {
            if (await price.ExecuteScalarAsync() is not long value)
                return (false, null);
            priceCents = value;
        }

        var bookingId = Guid.NewGuid();
        var token = Guid.NewGuid();
        await using (var insert = Command(
            $"""
            INSERT INTO bookings
                (id, idempotency_key, event_id, customer_id, amount_cents, status, lease_token, leased_until)
            VALUES ($1, $2, $3, $4, $5, 'pending', $6, {LeaseEnd})
            ON CONFLICT (idempotency_key) DO NOTHING
            """, connection, tx, bookingId, idempotencyKey, eventId, customerId, priceCents, token))
        {
            if (await insert.ExecuteNonQueryAsync() == 0)
                return (true, null);
        }

        var seated = await TakeSeatOrMarkSoldOutAsync(connection, tx, bookingId, eventId);
        await tx.CommitAsync();

        return (true, seated
            ? new BookingWork(bookingId, token, customerId, priceCents, Attempt: 1, Resumed: false, AttemptIsOld: false)
            : null);
    }

    /// <summary>Starts a new attempt for a released booking. Null when it is sold out by now or no longer released.</summary>
    public async Task<BookingWork?> RestartAsync(Booking booking)
    {
        await using var connection = await db.OpenConnectionAsync();
        await using var tx = await connection.BeginTransactionAsync();

        BookingWork work;
        await using (var restart = Command(
            $"""
            UPDATE bookings b
            SET status = 'pending', attempt = b.attempt + 1, attempt_started_at = now(),
                lease_token = $2, leased_until = {LeaseEnd}
            WHERE b.id = $1 AND b.status = 'released'
            RETURNING {WorkColumns}
            """, connection, tx, booking.Id, Guid.NewGuid()))
        await using (var reader = await restart.ExecuteReaderAsync())
        {
            if (!await reader.ReadAsync())
                return null;
            work = ReadWork(reader, resumed: false);
        }

        var seated = await TakeSeatOrMarkSoldOutAsync(connection, tx, booking.Id, booking.EventId);
        await tx.CommitAsync();
        return seated ? work : null;
    }

    /// <summary>Takes over a pending booking whose lease has ended. Null when someone else is working on it.</summary>
    public async Task<BookingWork?> ClaimAsync(Guid bookingId)
    {
        await using var command = Command(
            $"""
            UPDATE bookings b
            SET lease_token = $2, leased_until = {LeaseEnd}
            WHERE b.id = $1 AND b.status = 'pending' AND b.leased_until <= now()
            RETURNING {WorkColumns}
            """, bookingId, Guid.NewGuid());
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync() ? ReadWork(reader, resumed: true) : null;
    }

    /// <summary>Takes over pending bookings that nobody has worked on for a while.</summary>
    public async Task<List<BookingWork>> ClaimAbandonedAsync(int limit)
    {
        await using var command = Command(
            $"""
            WITH due AS MATERIALIZED (
                SELECT id FROM bookings
                WHERE status = 'pending' AND leased_until <= now() - interval '15 seconds'
                ORDER BY leased_until
                LIMIT $1
                FOR UPDATE SKIP LOCKED
            )
            UPDATE bookings b
            SET lease_token = $2, leased_until = {LeaseEnd}
            FROM due
            WHERE b.id = due.id
            RETURNING {WorkColumns}
            """, limit, Guid.NewGuid());
        await using var reader = await command.ExecuteReaderAsync();
        var claimed = new List<BookingWork>();
        while (await reader.ReadAsync())
            claimed.Add(ReadWork(reader, resumed: true));
        return claimed;
    }

    public async Task ConfirmAsync(BookingWork work, string? chargeId)
    {
        await using var command = Command(
            """
            UPDATE bookings SET status = 'confirmed', charge_id = $3
            WHERE id = $1 AND lease_token = $2 AND status = 'pending'
            """, work.BookingId, work.LeaseToken, (object?)chargeId ?? DBNull.Value);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>Ends an attempt that took no money and gives its seat back, in one statement.</summary>
    public async Task GiveUpSeatAsync(BookingWork work, string newStatus)
    {
        await using var command = Command(
            """
            WITH closed AS (
                UPDATE bookings SET status = $3
                WHERE id = $1 AND lease_token = $2 AND status = 'pending'
                RETURNING event_id
            )
            UPDATE events e SET seats_held = e.seats_held - 1
            FROM closed
            WHERE e.id = closed.event_id
            """, work.BookingId, work.LeaseToken, newStatus);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>Leaves the booking pending so that a client retry or the recovery worker can continue it.</summary>
    public async Task EndLeaseAsync(BookingWork work)
    {
        await using var command = Command(
            "UPDATE bookings SET leased_until = now() WHERE id = $1 AND lease_token = $2 AND status = 'pending'",
            work.BookingId, work.LeaseToken);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<bool> TakeSeatOrMarkSoldOutAsync(
        NpgsqlConnection connection, NpgsqlTransaction tx, Guid bookingId, Guid eventId)
    {
        // The row lock of this UPDATE serialises competing bookings across instances.
        await using (var seat = Command(
            "UPDATE events SET seats_held = seats_held + 1 WHERE id = $1 AND seats_held < capacity",
            connection, tx, eventId))
        {
            if (await seat.ExecuteNonQueryAsync() == 1)
                return true;
        }

        await using var soldOut = Command(
            "UPDATE bookings SET status = 'sold_out' WHERE id = $1", connection, tx, bookingId);
        await soldOut.ExecuteNonQueryAsync();
        return false;
    }

    private static BookingWork ReadWork(NpgsqlDataReader reader, bool resumed) => new(
        reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetInt64(3), reader.GetInt32(4),
        resumed, reader.GetBoolean(5));

    private NpgsqlCommand Command(string sql, params object[] values) =>
        AddValues(db.CreateCommand(sql), values);

    private static NpgsqlCommand Command(
        string sql, NpgsqlConnection connection, NpgsqlTransaction tx, params object[] values) =>
        AddValues(new NpgsqlCommand(sql, connection, tx), values);

    private static NpgsqlCommand AddValues(NpgsqlCommand command, object[] values)
    {
        foreach (var value in values)
            command.Parameters.Add(new NpgsqlParameter { Value = value });
        return command;
    }
}
