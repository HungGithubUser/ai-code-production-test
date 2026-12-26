using Npgsql;

namespace BookingService;

public static class BookingStatus
{
    /// <summary>No outcome yet and no seat held: just created, or given up after an incomplete payment.</summary>
    public const string Unreserved = "unreserved";

    /// <summary>A seat is held, the payment outcome is not known yet.</summary>
    public const string Pending = "pending";

    // Final outcomes. Only a confirmed booking holds a seat.
    public const string Confirmed = "confirmed";
    public const string Declined = "declined";
    public const string SoldOut = "sold_out";
}

public record EventDetails(Guid Id, string Name, int Capacity, long PriceCents, long SeatsBooked);

public record Booking(
    Guid Id,
    Guid EventId,
    string CustomerId,
    long AmountCents,
    string Status,
    int Attempts,
    Guid? LeaseId,
    bool LeaseExpired,
    bool HoldExpired);

/// <summary>
/// All database access. Every method is one short transaction; none is open during a provider call.
/// Work on a booking is serialised across instances by a lease (lease_id, lease_until).
/// Lock order is always booking row first, then event row.
/// </summary>
public sealed class BookingStore(NpgsqlDataSource db)
{
    public static readonly TimeSpan LeaseDuration = TimeSpan.FromSeconds(30);

    /// <summary>How long a seat stays held after the last payment attempt with an unknown outcome.</summary>
    private static readonly TimeSpan HoldDuration = TimeSpan.FromMinutes(2);

    /// <summary>When the reconciliation worker looks at a booking whose attempt never finished.</summary>
    private static readonly TimeSpan CheckAfterClaim = LeaseDuration + TimeSpan.FromSeconds(5);

    private const string Columns =
        """
        id, event_id, customer_id, amount_cents, status, attempts, lease_id,
        lease_until <= clock_timestamp() as lease_expired,
        coalesce(last_attempt_at <= clock_timestamp() - hold_duration, true) as hold_expired
        """;

    public async Task CreateSchemaAsync()
    {
        await using var conn = await db.OpenConnectionAsync();
        await using var tx = await conn.BeginTransactionAsync();

        // Two instances may start at once; "if not exists" alone is not safe under concurrency.
        await ExecuteAsync(conn, tx, "select pg_advisory_xact_lock(7203114501)");
        await ExecuteAsync(conn, tx,
            """
            create table if not exists events (
                id          uuid    primary key,
                name        text    not null,
                capacity    integer not null check (capacity >= 0),
                price_cents bigint  not null check (price_cents >= 0),
                seats_held  integer not null default 0,
                check (seats_held between 0 and capacity)
            )
            """);
        await ExecuteAsync(conn, tx,
            """
            create table if not exists bookings (
                id              uuid        primary key,
                event_id        uuid        not null references events (id),
                customer_id     text        not null,
                idempotency_key text        not null unique,
                amount_cents    bigint      not null,
                status          text        not null
                    check (status in ('unreserved', 'pending', 'confirmed', 'declined', 'sold_out')),
                charge_id       text,
                attempts        integer     not null default 0,
                last_attempt_at timestamptz,
                hold_duration   interval    not null,
                lease_id        uuid,
                lease_until     timestamptz not null default '-infinity',
                next_check_at   timestamptz,
                created_at      timestamptz not null default now()
            )
            """);
        await ExecuteAsync(conn, tx,
            "create index if not exists bookings_confirmed on bookings (event_id) where status = 'confirmed'");
        await ExecuteAsync(conn, tx,
            "create index if not exists bookings_next_check on bookings (next_check_at) where next_check_at is not null");
        await tx.CommitAsync();
    }

    public async Task<Guid> CreateEventAsync(string name, int capacity, long priceCents)
    {
        var id = Guid.CreateVersion7();
        await using var conn = await db.OpenConnectionAsync();
        await ExecuteAsync(conn, null,
            "insert into events (id, name, capacity, price_cents) values ($1, $2, $3, $4)",
            id, name, capacity, priceCents);
        return id;
    }

    public async Task<EventDetails?> GetEventAsync(Guid id)
    {
        await using var conn = await db.OpenConnectionAsync();
        await using var cmd = Command(conn, null,
            """
            select e.id, e.name, e.capacity, e.price_cents,
                   (select count(*) from bookings b where b.event_id = e.id and b.status = 'confirmed')
            from events e
            where e.id = $1
            """, id);
        await using var reader = await cmd.ExecuteReaderAsync();
        return await reader.ReadAsync()
            ? new EventDetails(reader.GetGuid(0), reader.GetString(1), reader.GetInt32(2),
                reader.GetInt64(3), reader.GetInt64(4))
            : null;
    }

    /// <summary>
    /// Finds or creates the booking for an idempotency key, and if it still needs a payment, holds a
    /// seat and takes the lease. <c>Claimed</c> tells whether the caller now holds the lease.
    /// Returns a null booking when the event does not exist.
    /// </summary>
    public async Task<(Booking? Booking, bool Claimed)> BeginAsync(Guid eventId, string customerId, string key)
    {
        await using var conn = await db.OpenConnectionAsync();
        await using var tx = await conn.BeginTransactionAsync();

        const string selectByKey = $"select {Columns} from bookings where idempotency_key = $1 for update";

        var booking = await ReadBookingAsync(conn, tx, selectByKey, key);
        if (booking is null)
        {
            // A concurrent insert of the same key makes this wait, then do nothing.
            await ExecuteAsync(conn, tx,
                """
                insert into bookings (id, event_id, customer_id, idempotency_key, amount_cents, status, hold_duration)
                select $1, e.id, $3, $4, e.price_cents, 'unreserved', $5
                from events e
                where e.id = $2
                on conflict (idempotency_key) do nothing
                """,
                Guid.CreateVersion7(), eventId, customerId, key, HoldDuration);
            booking = await ReadBookingAsync(conn, tx, selectByKey, key);
            if (booking is null)
                return (null, false);
        }

        var claim = false;
        if (booking.Status == BookingStatus.Unreserved)
        {
            claim = await TryHoldSeatAsync(conn, tx, booking.EventId);
            if (!claim)
            {
                booking = await ReadBookingAsync(conn, tx,
                    $"update bookings set status = 'sold_out' where id = $1 returning {Columns}", booking.Id);
            }
        }
        else if (booking.Status == BookingStatus.Pending)
        {
            claim = booking.LeaseExpired;
        }

        if (claim)
        {
            booking = await ReadBookingAsync(conn, tx,
                $"""
                update bookings
                set status = 'pending',
                    attempts = attempts + 1,
                    last_attempt_at = clock_timestamp(),
                    lease_id = $2,
                    lease_until = clock_timestamp() + $3,
                    next_check_at = clock_timestamp() + $4
                where id = $1
                returning {Columns}
                """,
                booking!.Id, Guid.NewGuid(), LeaseDuration, CheckAfterClaim);
        }

        await tx.CommitAsync();
        return (booking, claim);
    }

    /// <summary>
    /// Records that the customer has been charged. Works without the lease, because the charge is a fact
    /// whoever reports it. If the result is not confirmed, the charge has to be refunded; the booking
    /// is then scheduled for the reconciliation worker.
    /// </summary>
    public async Task<Booking> SettleChargedAsync(Guid bookingId, string chargeId)
    {
        await using var conn = await db.OpenConnectionAsync();
        await using var tx = await conn.BeginTransactionAsync();

        var booking = await ReadBookingAsync(conn, tx,
            $"select {Columns} from bookings where id = $1 for update", bookingId)
            ?? throw new InvalidOperationException($"Booking {bookingId} does not exist.");

        if (booking.Status == BookingStatus.Confirmed)
            return booking;

        var hasSeat = booking.Status == BookingStatus.Pending
            || (booking.Status == BookingStatus.Unreserved && await TryHoldSeatAsync(conn, tx, booking.EventId));

        if (hasSeat)
        {
            booking = await ReadBookingAsync(conn, tx,
                $"""
                update bookings
                set status = 'confirmed', charge_id = $2, next_check_at = null
                where id = $1
                returning {Columns}
                """, bookingId, chargeId);
        }
        else
        {
            booking = await ReadBookingAsync(conn, tx,
                $"""
                update bookings
                set status = case when status = 'unreserved' then 'sold_out' else status end,
                    charge_id = $2,
                    next_check_at = clock_timestamp()
                where id = $1
                returning {Columns}
                """, bookingId, chargeId);
        }

        await tx.CommitAsync();
        return booking!;
    }

    /// <summary>
    /// Ends a pending booking without payment (declined or unreserved) and frees its seat.
    /// The provider is checked once more later, in case an earlier timed-out charge still went through.
    /// Returns false when the caller no longer holds the lease; nothing is changed then.
    /// </summary>
    public async Task<bool> CloseUnpaidAsync(Booking booking, string status, TimeSpan checkAgainAfter)
    {
        await using var conn = await db.OpenConnectionAsync();
        await using var tx = await conn.BeginTransactionAsync();

        var updated = await ExecuteAsync(conn, tx,
            """
            update bookings
            set status = $3, lease_until = clock_timestamp(), next_check_at = clock_timestamp() + $4
            where id = $1 and lease_id = $2 and status = 'pending'
            """,
            booking.Id, booking.LeaseId!.Value, status, checkAgainAfter);
        if (updated == 0)
            return false;

        await ExecuteAsync(conn, tx,
            "update events set seats_held = seats_held - 1 where id = $1", booking.EventId);
        await tx.CommitAsync();
        return true;
    }

    /// <summary>Gives the lease back and schedules the next reconciliation check.</summary>
    public async Task ReleaseAsync(Booking booking, TimeSpan checkAfter)
    {
        await using var conn = await db.OpenConnectionAsync();
        await ExecuteAsync(conn, null,
            """
            update bookings
            set lease_until = clock_timestamp(), next_check_at = clock_timestamp() + $3
            where id = $1 and lease_id = $2 and status <> 'confirmed'
            """,
            booking.Id, booking.LeaseId!.Value, checkAfter);
    }

    /// <summary>Gives the lease back; the booking needs no further checks.</summary>
    public async Task FinishCheckAsync(Booking booking)
    {
        await using var conn = await db.OpenConnectionAsync();
        await ExecuteAsync(conn, null,
            """
            update bookings
            set lease_until = clock_timestamp(), next_check_at = null
            where id = $1 and lease_id = $2 and status <> 'pending'
            """,
            booking.Id, booking.LeaseId!.Value);
    }

    /// <summary>Takes the lease on one booking that is due for reconciliation, if there is any.</summary>
    public async Task<Booking?> ClaimDueCheckAsync()
    {
        await using var conn = await db.OpenConnectionAsync();
        return await ReadBookingAsync(conn, null,
            $"""
            update bookings
            set lease_id = $1, lease_until = clock_timestamp() + $2
            where id = (
                select id from bookings
                where next_check_at <= now() and lease_until <= now()
                order by next_check_at
                limit 1
                for update skip locked)
            returning {Columns}
            """, Guid.NewGuid(), LeaseDuration);
    }

    private static async Task<bool> TryHoldSeatAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid eventId) =>
        await ExecuteAsync(conn, tx,
            "update events set seats_held = seats_held + 1 where id = $1 and seats_held < capacity", eventId) == 1;

    private static async Task<Booking?> ReadBookingAsync(
        NpgsqlConnection conn, NpgsqlTransaction? tx, string sql, params object[] parameters)
    {
        await using var cmd = Command(conn, tx, sql, parameters);
        await using var reader = await cmd.ExecuteReaderAsync();
        if (!await reader.ReadAsync())
            return null;

        return new Booking(
            reader.GetGuid(0),
            reader.GetGuid(1),
            reader.GetString(2),
            reader.GetInt64(3),
            reader.GetString(4),
            reader.GetInt32(5),
            reader.IsDBNull(6) ? null : reader.GetGuid(6),
            reader.GetBoolean(7),
            reader.GetBoolean(8));
    }

    private static async Task<int> ExecuteAsync(
        NpgsqlConnection conn, NpgsqlTransaction? tx, string sql, params object[] parameters)
    {
        await using var cmd = Command(conn, tx, sql, parameters);
        return await cmd.ExecuteNonQueryAsync();
    }

    private static NpgsqlCommand Command(
        NpgsqlConnection conn, NpgsqlTransaction? tx, string sql, params object[] parameters)
    {
        var cmd = new NpgsqlCommand(sql, conn, tx);
        foreach (var value in parameters)
            cmd.Parameters.Add(new NpgsqlParameter { Value = value });
        return cmd;
    }
}
