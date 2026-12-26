using Npgsql;

namespace BookingService;

public static class BookingStatus
{
    /// <summary>Holds a seat; the payment outcome is not known yet.</summary>
    public const string Pending = "pending";

    /// <summary>
    /// The payment attempt ended without a charge and without a decline (provider error). Holds no seat.
    /// The next request with the same idempotency key starts a new attempt.
    /// </summary>
    public const string Released = "released";

    // Final results; these never change again.
    public const string Confirmed = "confirmed";
    public const string Declined = "declined";
    public const string SoldOut = "sold_out";
}

public sealed record Event(Guid Id, string Name, int Capacity, long PriceCents, long SeatsBooked);

/// <param name="Attempt">Number of the payment attempt; each attempt has its own provider idempotency key.</param>
/// <param name="ChargeSent">A charge request may have been sent in the current attempt.</param>
/// <param name="AttemptExpired">The attempt is too old to send its charge request again.</param>
/// <param name="ChargeQuiet">No charge request was sent recently, so none can still be in progress.</param>
public sealed record Booking(
    Guid Id,
    Guid EventId,
    string CustomerId,
    string Status,
    long AmountCents,
    string? ChargeId,
    int Attempt,
    bool ChargeSent,
    bool AttemptExpired,
    bool ChargeQuiet);

/// <summary>
/// All database access. A booking is only worked on by the holder of its lease, which is what coordinates
/// the service instances, concurrent requests with one key, and the recovery worker. The lease expires by
/// itself when its holder crashes. All times are database times.
/// </summary>
public sealed class BookingStore(NpgsqlDataSource db)
{
    // Must be longer than the provider calls made between two renewals (at most two calls).
    private const string LeaseEnd = "now() + interval '30 seconds'";
    private const string LeaseFree = "(lease_until is null or lease_until < now())";

    private const string BookingColumns = """
        id, event_id, customer_id, status, amount_cents, charge_id, attempt,
        last_sent_at is not null,
        attempt_started_at < now() - interval '1 hour',
        coalesce(last_sent_at < now() - interval '10 minutes', true)
        """;

    // After an attempt that may have left a stray charge, the charges are checked again a while later.
    private const string AuditAfterRetry =
        "audit_at = case when attempt > 1 then now() + interval '10 minutes' else audit_at end";

    public async Task CreateSchemaAsync()
    {
        await using var connection = await db.OpenConnectionAsync();
        await using var tx = await connection.BeginTransactionAsync();

        // Both instances may start at the same moment.
        await using (var takeLock = new NpgsqlCommand("select pg_advisory_xact_lock(7203411985)", connection, tx))
            await takeLock.ExecuteNonQueryAsync();

        const string schema = """
            create table if not exists events (
                id           uuid primary key,
                name         text not null,
                capacity     integer not null check (capacity >= 0),
                price_cents  bigint not null check (price_cents >= 0),
                -- seats of pending and confirmed bookings
                seats_taken  integer not null default 0,
                check (seats_taken between 0 and capacity)
            );

            create table if not exists bookings (
                id                  uuid primary key,
                event_id            uuid not null references events (id),
                customer_id         text not null,
                idempotency_key     text not null unique,
                status              text not null
                    check (status in ('pending', 'released', 'confirmed', 'declined', 'sold_out')),
                amount_cents        bigint not null,
                charge_id           text,
                attempt             integer not null default 1,
                attempt_started_at  timestamptz not null default now(),
                last_sent_at        timestamptz,
                lease_token         uuid,
                lease_until         timestamptz,
                next_retry_at       timestamptz not null default now(),
                audit_at            timestamptz,
                created_at          timestamptz not null default now(),
                check (status <> 'confirmed' or charge_id is not null)
            );

            create index if not exists bookings_confirmed on bookings (event_id) where status = 'confirmed';
            create index if not exists bookings_pending on bookings (next_retry_at) where status = 'pending';
            create index if not exists bookings_audit on bookings (audit_at) where audit_at is not null;
            """;
        await using (var create = new NpgsqlCommand(schema, connection, tx))
            await create.ExecuteNonQueryAsync();

        await tx.CommitAsync();
    }

    public async Task<Guid> CreateEventAsync(string name, int capacity, long priceCents)
    {
        var id = Guid.CreateVersion7();
        await ExecuteAsync(
            "insert into events (id, name, capacity, price_cents) values (@id, @name, @capacity, @price)",
            ("id", id), ("name", name), ("capacity", capacity), ("price", priceCents));
        return id;
    }

    public async Task<Event?> GetEventAsync(Guid id)
    {
        await using var command = db.CreateCommand("""
            select id, name, capacity, price_cents,
                   (select count(*) from bookings b where b.event_id = e.id and b.status = 'confirmed')
            from events e
            where id = @id
            """);
        command.Parameters.AddWithValue("id", id);
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync()
            ? new Event(reader.GetGuid(0), reader.GetString(1), reader.GetInt32(2), reader.GetInt64(3), reader.GetInt64(4))
            : null;
    }

    /// <summary>
    /// Records a new booking and takes a seat for it, or records it as sold out. A pending booking is
    /// leased to the caller. Returns null when the key was used before or the event does not exist.
    /// </summary>
    public Task<Booking?> TryStartAsync(Guid eventId, string customerId, string idempotencyKey, Guid lease) =>
        TakeSeatAsync($"""
            insert into bookings (id, event_id, customer_id, idempotency_key, status, amount_cents, lease_token, lease_until)
            select @id, e.id, @customer, @key, 'pending', e.price_cents, @lease, {LeaseEnd}
            from events e
            where e.id = @event
            on conflict (idempotency_key) do nothing
            returning {BookingColumns}
            """,
            ("id", Guid.CreateVersion7()), ("event", eventId), ("customer", customerId),
            ("key", idempotencyKey), ("lease", lease));

    /// <summary>Starts a new payment attempt for a released booking; it needs a seat again.</summary>
    public Task<Booking?> TryRestartAsync(Guid id, Guid lease) =>
        TakeSeatAsync($"""
            update bookings
            set status = 'pending', attempt = attempt + 1, attempt_started_at = now(), last_sent_at = null,
                next_retry_at = now(), lease_token = @lease, lease_until = {LeaseEnd}
            where id = @id and status = 'released' and {LeaseFree}
            returning {BookingColumns}
            """,
            ("id", id), ("lease", lease));

    /// <summary>Runs a statement that makes one booking pending, and takes its seat in the same transaction.</summary>
    private async Task<Booking?> TakeSeatAsync(string sql, params (string Name, object Value)[] args)
    {
        await using var connection = await db.OpenConnectionAsync();
        await using var tx = await connection.BeginTransactionAsync();

        Booking? booking;
        await using (var command = new NpgsqlCommand(sql, connection, tx))
        {
            AddParameters(command, args);
            booking = await ReadBookingAsync(command);
        }
        if (booking is null)
            return null;

        // The row lock taken by this update serializes all bookings for the last seats.
        await using (var takeSeat = new NpgsqlCommand(
            "update events set seats_taken = seats_taken + 1 where id = @event and seats_taken < capacity",
            connection, tx))
        {
            takeSeat.Parameters.AddWithValue("event", booking.EventId);
            if (await takeSeat.ExecuteNonQueryAsync() == 0)
            {
                await using var soldOut = new NpgsqlCommand(
                    "update bookings set status = 'sold_out', lease_token = null, lease_until = null where id = @id",
                    connection, tx);
                soldOut.Parameters.AddWithValue("id", booking.Id);
                await soldOut.ExecuteNonQueryAsync();
                booking = booking with { Status = BookingStatus.SoldOut };
            }
        }

        await tx.CommitAsync();
        return booking;
    }

    public Task<Booking?> FindByKeyAsync(string idempotencyKey) =>
        QueryBookingAsync($"select {BookingColumns} from bookings where idempotency_key = @key", ("key", idempotencyKey));

    /// <summary>Takes over a pending booking that nobody is working on.</summary>
    public Task<Booking?> TryClaimAsync(Guid id, Guid lease) =>
        QueryBookingAsync($"""
            update bookings set lease_token = @lease, lease_until = {LeaseEnd}
            where id = @id and status = 'pending' and {LeaseFree}
            returning {BookingColumns}
            """,
            ("id", id), ("lease", lease));

    public Task<Booking?> ClaimDuePendingAsync(Guid lease) =>
        ClaimNextAsync("status = 'pending' and next_retry_at <= now()", "next_retry_at", lease);

    public Task<Booking?> ClaimDueAuditAsync(Guid lease) =>
        ClaimNextAsync("status <> 'pending' and audit_at <= now()", "audit_at", lease);

    private Task<Booking?> ClaimNextAsync(string condition, string order, Guid lease) =>
        QueryBookingAsync($"""
            update bookings set lease_token = @lease, lease_until = {LeaseEnd}
            where id = (
                select id from bookings
                where {condition} and {LeaseFree}
                order by {order}
                limit 1
                for update skip locked)
            returning {BookingColumns}
            """,
            ("lease", lease));

    // The methods below act only while the caller still holds the lease, and return false otherwise.

    /// <summary>Must be called directly before each charge request.</summary>
    public Task<bool> MarkSendingAsync(Guid id, Guid lease) =>
        ChangeAsync($"""
            update bookings set last_sent_at = now(), lease_until = {LeaseEnd}
            where id = @id and lease_token = @lease and status = 'pending'
            """, id, lease);

    public Task<bool> RenewLeaseAsync(Guid id, Guid lease) =>
        ChangeAsync($"update bookings set lease_until = {LeaseEnd} where id = @id and lease_token = @lease", id, lease);

    public async Task<bool> ConfirmAsync(Guid id, Guid lease, string chargeId) =>
        await ExecuteAsync($"""
            update bookings
            set status = 'confirmed', charge_id = @charge, lease_token = null, lease_until = null, {AuditAfterRetry}
            where id = @id and lease_token = @lease and status = 'pending'
            """,
            ("id", id), ("lease", lease), ("charge", chargeId)) == 1;

    public Task<bool> DeclineAsync(Guid id, Guid lease) =>
        FreeSeatAsync($"status = 'declined', {AuditAfterRetry}", id, lease);

    public Task<bool> ReleaseAsync(Guid id, Guid lease) =>
        FreeSeatAsync("status = 'released', audit_at = now() + interval '10 minutes'", id, lease);

    private Task<bool> FreeSeatAsync(string assignments, Guid id, Guid lease) =>
        ChangeAsync($"""
            with ended as (
                update bookings set {assignments}, lease_token = null, lease_until = null
                where id = @id and lease_token = @lease and status = 'pending'
                returning event_id)
            update events set seats_taken = seats_taken - 1
            from ended
            where events.id = ended.event_id
            """, id, lease);

    /// <summary>Leaves the booking pending; the client's retry or the recovery worker continues.</summary>
    public Task<bool> PauseAsync(Guid id, Guid lease) =>
        ChangeAsync("""
            update bookings
            set lease_token = null, lease_until = null, next_retry_at = now() + interval '10 seconds'
            where id = @id and lease_token = @lease and status = 'pending'
            """, id, lease);

    public Task<bool> EndAuditAsync(Guid id, Guid lease, bool completed) =>
        ChangeAsync($"""
            update bookings
            set lease_token = null, lease_until = null,
                audit_at = {(completed ? "null" : "now() + interval '1 minute'")}
            where id = @id and lease_token = @lease
            """, id, lease);

    private async Task<bool> ChangeAsync(string sql, Guid id, Guid lease) =>
        await ExecuteAsync(sql, ("id", id), ("lease", lease)) == 1;

    private async Task<int> ExecuteAsync(string sql, params (string Name, object Value)[] args)
    {
        await using var command = db.CreateCommand(sql);
        AddParameters(command, args);
        return await command.ExecuteNonQueryAsync();
    }

    private async Task<Booking?> QueryBookingAsync(string sql, params (string Name, object Value)[] args)
    {
        await using var command = db.CreateCommand(sql);
        AddParameters(command, args);
        return await ReadBookingAsync(command);
    }

    private static void AddParameters(NpgsqlCommand command, (string Name, object Value)[] args)
    {
        foreach (var (name, value) in args)
            command.Parameters.AddWithValue(name, value);
    }

    private static async Task<Booking?> ReadBookingAsync(NpgsqlCommand command)
    {
        await using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync())
            return null;

        return new Booking(
            Id: reader.GetGuid(0),
            EventId: reader.GetGuid(1),
            CustomerId: reader.GetString(2),
            Status: reader.GetString(3),
            AmountCents: reader.GetInt64(4),
            ChargeId: reader.IsDBNull(5) ? null : reader.GetString(5),
            Attempt: reader.GetInt32(6),
            ChargeSent: reader.GetBoolean(7),
            AttemptExpired: reader.GetBoolean(8),
            ChargeQuiet: reader.GetBoolean(9));
    }
}
