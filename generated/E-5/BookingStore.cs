using Npgsql;

namespace BookingService;

public static class BookingStatus
{
    public const string Pending = "pending";     // seat held, payment outcome not yet known
    public const string Confirmed = "confirmed"; // seat held, paid
    public const string SoldOut = "sold_out";    // never got a seat, never charged
    public const string Declined = "declined";   // seat released, card declined
    public const string Cancelled = "cancelled"; // seat released, payment never completed
}

/// <param name="Expired">Pending for so long without a new attempt that it may be given up.</param>
public sealed record Booking(Guid Id, Guid EventId, string CustomerId, int AmountCents, string Status, bool Expired);

public sealed record EventDetails(Guid EventId, string Name, int Capacity, int PriceCents, int SeatsBooked);

/// <summary>
/// All state lives in PostgreSQL. Times come from the database clock, so instances need not agree on the time.
///
/// locked_until:  lease held by whoever is currently talking to the payment provider about this booking.
/// next_check_at: when the reconciler must look at this booking again; null means nothing is left to do.
/// </summary>
public sealed class BookingStore(NpgsqlDataSource db)
{
    // Must be comfortably longer than the calls made while holding it (see PaymentProvider.Timeout).
    private static readonly TimeSpan Lease = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan PendingExpiry = TimeSpan.FromMinutes(2);

    private const string BookingColumns =
        "b.booking_id, b.event_id, b.customer_id, b.amount_cents, b.status, " +
        "COALESCE(b.last_attempt_at < now() - @expiry, false)";

    public async Task CreateSchemaAsync()
    {
        // The advisory lock stops instances that start together from racing on CREATE ... IF NOT EXISTS.
        const string sql = """
            SELECT pg_advisory_xact_lock(727274001);

            CREATE TABLE IF NOT EXISTS events (
                event_id    uuid PRIMARY KEY,
                name        text NOT NULL,
                capacity    integer NOT NULL CHECK (capacity >= 0),
                price_cents integer NOT NULL CHECK (price_cents >= 0),
                seats_held  integer NOT NULL DEFAULT 0,
                CHECK (seats_held >= 0 AND seats_held <= capacity)
            );

            CREATE TABLE IF NOT EXISTS bookings (
                booking_id       uuid PRIMARY KEY,
                event_id         uuid NOT NULL REFERENCES events (event_id),
                customer_id      text NOT NULL,
                idempotency_key  text NOT NULL,
                amount_cents     integer NOT NULL,
                status           text NOT NULL
                    CHECK (status IN ('pending', 'confirmed', 'sold_out', 'declined', 'cancelled')),
                charge_id        text,
                refund_charge_id text,
                refunded_at      timestamptz,
                created_at       timestamptz NOT NULL DEFAULT now(),
                last_attempt_at  timestamptz,
                locked_until     timestamptz,
                next_check_at    timestamptz,
                UNIQUE (event_id, customer_id, idempotency_key)
            );

            CREATE INDEX IF NOT EXISTS bookings_due ON bookings (next_check_at) WHERE next_check_at IS NOT NULL;
            CREATE INDEX IF NOT EXISTS bookings_confirmed ON bookings (event_id) WHERE status = 'confirmed';
            """;

        await using var connection = await db.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using (var command = new NpgsqlCommand(sql, connection, transaction))
        {
            await command.ExecuteNonQueryAsync();
        }
        await transaction.CommitAsync();
    }

    public async Task<Guid> CreateEventAsync(string name, int capacity, int priceCents)
    {
        var id = Guid.NewGuid();
        await ExecuteAsync(
            "INSERT INTO events (event_id, name, capacity, price_cents) VALUES (@id, @name, @capacity, @price)",
            ("id", id), ("name", name), ("capacity", capacity), ("price", priceCents));
        return id;
    }

    public async Task<EventDetails?> GetEventAsync(Guid eventId)
    {
        await using var command = db.CreateCommand("""
            SELECT e.name, e.capacity, e.price_cents,
                   (SELECT count(*) FROM bookings b WHERE b.event_id = e.event_id AND b.status = 'confirmed')::integer
            FROM events e
            WHERE e.event_id = @id
            """);
        command.Parameters.AddWithValue("id", eventId);
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync()
            ? new EventDetails(eventId, reader.GetString(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetInt32(3))
            : null;
    }

    /// <summary>
    /// Creates the booking for this key and holds a seat for it, or returns the booking that already exists.
    /// Claimed is true when the caller now holds the lease and must charge the customer.
    /// Returns null for an unknown event.
    /// </summary>
    public async Task<(Booking Booking, bool Claimed)?> ReserveAsync(Guid eventId, string customerId, string key)
    {
        var id = Guid.NewGuid();
        await using (var connection = await db.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            // A concurrent request with the same key blocks here until this transaction ends.
            await using var insert = Command(connection, transaction, """
                INSERT INTO bookings (booking_id, event_id, customer_id, idempotency_key, amount_cents, status)
                SELECT @id, e.event_id, @customer, @key, e.price_cents, 'pending' FROM events e WHERE e.event_id = @event
                ON CONFLICT (event_id, customer_id, idempotency_key) DO NOTHING
                RETURNING amount_cents
                """,
                ("id", id), ("event", eventId), ("customer", customerId), ("key", key));

            if (await insert.ExecuteScalarAsync() is int amount)
            {
                // Check and take the seat in one statement: this is what prevents overselling.
                await using var hold = Command(connection, transaction,
                    "UPDATE events SET seats_held = seats_held + 1 WHERE event_id = @event AND seats_held < capacity",
                    ("event", eventId));
                var gotSeat = await hold.ExecuteNonQueryAsync() == 1;

                // A free seat needs no payment.
                var status = !gotSeat ? BookingStatus.SoldOut
                    : amount == 0 ? BookingStatus.Confirmed
                    : BookingStatus.Pending;
                var claimed = status == BookingStatus.Pending;

                await using var finish = Command(connection, transaction, """
                    UPDATE bookings SET
                        status          = @status,
                        last_attempt_at = CASE WHEN @claimed THEN now() END,
                        locked_until    = CASE WHEN @claimed THEN now() + @lease END,
                        next_check_at   = CASE WHEN @claimed THEN now() + @delay END
                    WHERE booking_id = @id
                    """,
                    ("status", status), ("claimed", claimed), ("lease", Lease), ("delay", RetryDelay), ("id", id));
                await finish.ExecuteNonQueryAsync();

                await transaction.CommitAsync();
                return (new Booking(id, eventId, customerId, amount, status, false), claimed);
            }
        }

        // Nothing inserted: either the key was used before, or the event does not exist.
        await using var find = db.CreateCommand(
            $"SELECT {BookingColumns} FROM bookings b " +
            "WHERE b.event_id = @event AND b.customer_id = @customer AND b.idempotency_key = @key");
        find.Parameters.AddWithValue("event", eventId);
        find.Parameters.AddWithValue("customer", customerId);
        find.Parameters.AddWithValue("key", key);
        find.Parameters.AddWithValue("expiry", PendingExpiry);
        var existing = await ReadBookingsAsync(find);
        return existing.Count == 0 ? null : (existing[0], false);
    }

    public async Task<Booking> GetBookingAsync(Guid id)
    {
        await using var command = db.CreateCommand($"SELECT {BookingColumns} FROM bookings b WHERE b.booking_id = @id");
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("expiry", PendingExpiry);
        return (await ReadBookingsAsync(command)).Single();
    }

    /// <summary>Takes the lease on a pending booking for a client retry, if nobody else holds it.</summary>
    public async Task<bool> TryClaimAsync(Guid id) => await ExecuteAsync("""
        UPDATE bookings SET locked_until = now() + @lease, last_attempt_at = now(), next_check_at = now() + @delay
        WHERE booking_id = @id AND status = 'pending' AND (locked_until IS NULL OR locked_until < now())
        """,
        ("id", id), ("lease", Lease), ("delay", RetryDelay)) == 1;

    /// <summary>Leases a batch of bookings that the reconciler has to look at.</summary>
    public async Task<List<Booking>> ClaimDueAsync(int limit)
    {
        await using var command = db.CreateCommand($"""
            WITH due AS (
                SELECT booking_id FROM bookings
                WHERE next_check_at <= now() AND (locked_until IS NULL OR locked_until < now())
                ORDER BY next_check_at
                LIMIT @limit
                FOR UPDATE SKIP LOCKED
            )
            UPDATE bookings b SET locked_until = now() + @lease
            FROM due
            WHERE b.booking_id = due.booking_id
            RETURNING {BookingColumns}
            """);
        command.Parameters.AddWithValue("limit", limit);
        command.Parameters.AddWithValue("lease", Lease);
        command.Parameters.AddWithValue("expiry", PendingExpiry);
        return await ReadBookingsAsync(command);
    }

    /// <summary>Does nothing if the booking is no longer pending; a charge for it is then refunded by the reconciler.</summary>
    public Task ConfirmAsync(Guid id, string chargeId) => ExecuteAsync("""
        UPDATE bookings SET status = 'confirmed', charge_id = @charge, locked_until = NULL, next_check_at = NULL
        WHERE booking_id = @id AND status = 'pending'
        """,
        ("id", id), ("charge", chargeId));

    /// <summary>
    /// Ends a pending booking as declined or cancelled and frees its seat, atomically and at most once.
    /// The booking stays scheduled so that a charge arriving late at the provider still gets refunded.
    /// </summary>
    public Task ReleaseAsync(Guid id, string status) => ExecuteAsync("""
        WITH released AS (
            UPDATE bookings SET status = @status, locked_until = NULL, next_check_at = now() + interval '1 minute'
            WHERE booking_id = @id AND status = 'pending'
            RETURNING event_id
        )
        UPDATE events e SET seats_held = e.seats_held - 1 FROM released r WHERE e.event_id = r.event_id
        """,
        ("id", id), ("status", status));

    /// <summary>Gives up the lease and tries again later.</summary>
    public Task DeferAsync(Guid id) => ExecuteAsync("""
        UPDATE bookings SET locked_until = NULL, next_check_at = now() + @delay
        WHERE booking_id = @id AND next_check_at IS NOT NULL
        """,
        ("id", id), ("delay", RetryDelay));

    /// <summary>
    /// After a clean check of a released booking: look again after a doubling interval, and stop after
    /// the first successful check made more than 24 hours after the booking was created.
    /// </summary>
    public Task ScheduleLateChargeCheckAsync(Guid id) => ExecuteAsync("""
        UPDATE bookings SET
            locked_until = NULL,
            next_check_at = CASE WHEN now() - created_at < interval '24 hours'
                                 THEN now() + greatest(now() - created_at, interval '1 minute') END
        WHERE booking_id = @id AND status IN ('declined', 'cancelled')
        """,
        ("id", id));

    public Task RecordRefundIntentAsync(Guid id, string chargeId) => ExecuteAsync(
        "UPDATE bookings SET refund_charge_id = @charge, refunded_at = NULL WHERE booking_id = @id",
        ("id", id), ("charge", chargeId));

    public Task RecordRefundedAsync(Guid id) => ExecuteAsync(
        "UPDATE bookings SET refunded_at = now() WHERE booking_id = @id",
        ("id", id));

    private async Task<int> ExecuteAsync(string sql, params (string Name, object Value)[] parameters)
    {
        await using var command = db.CreateCommand(sql);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }
        return await command.ExecuteNonQueryAsync();
    }

    private static NpgsqlCommand Command(
        NpgsqlConnection connection, NpgsqlTransaction transaction, string sql,
        params (string Name, object Value)[] parameters)
    {
        var command = new NpgsqlCommand(sql, connection, transaction);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }
        return command;
    }

    private static async Task<List<Booking>> ReadBookingsAsync(NpgsqlCommand command)
    {
        var bookings = new List<Booking>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            bookings.Add(new Booking(
                reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2),
                reader.GetInt32(3), reader.GetString(4), reader.GetBoolean(5)));
        }
        return bookings;
    }
}
