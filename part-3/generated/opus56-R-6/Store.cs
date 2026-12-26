using Npgsql;

namespace BookingService;

public static class BookingStatus
{
    /// <summary>Holds a seat; the payment outcome is not known yet.</summary>
    public const string Pending = "pending";

    /// <summary>Paid. Final.</summary>
    public const string Confirmed = "confirmed";

    /// <summary>No money taken, no seat held. Final.</summary>
    public const string Declined = "declined";

    /// <summary>No seat was free, nothing was charged. Final.</summary>
    public const string SoldOut = "sold_out";

    /// <summary>
    /// The payment attempt failed and certainly took no money. Holds no seat. Not final: the client
    /// got a 5xx, and its retry takes a seat again and starts a new payment attempt.
    /// </summary>
    public const string Released = "released";
}

public record EventDetails(Guid EventId, string Name, int Capacity, long PriceCents, long SeatsBooked);

public record Booking(Guid Id, Guid EventId, string CustomerId, long AmountCents, string Status, int Attempt);

/// <summary>The temporary exclusive right to run the payment of a pending booking.</summary>
/// <param name="FirstSend">The current payment key has certainly never been sent to the provider.</param>
/// <param name="KeyExpired">The provider may have forgotten the current payment key; do not send it again.</param>
public record Claim(Booking Booking, Guid LeaseToken, bool FirstSend, bool KeyExpired);

/// <param name="Booking">Null when the event does not exist.</param>
/// <param name="Claim">Set when the caller must now run the payment.</param>
public record Reservation(Booking? Booking, Claim? Claim);

public sealed class Store(NpgsqlDataSource dataSource)
{
    // Must exceed the worst-case duration of BookingProcessor.RunPaymentAsync (20 s of provider timeouts).
    private const string Lease = "interval '30 seconds'";

    // The provider keeps keys for at least 24 hours; stay safely below that.
    private const string KeyLifetime = "interval '23 hours'";

    private const string BookingColumns = "id, event_id, customer_id, amount_cents, status, attempt";

    public async Task CreateSchemaAsync()
    {
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();

        // Both instances may start at the same time; CREATE ... IF NOT EXISTS alone is not race-free.
        await ExecuteAsync(connection, "SELECT pg_advisory_xact_lock(727401)");
        await ExecuteAsync(connection, """
            CREATE TABLE IF NOT EXISTS events (
                id          uuid PRIMARY KEY,
                name        text NOT NULL,
                capacity    integer NOT NULL CHECK (capacity >= 0),
                price_cents bigint NOT NULL CHECK (price_cents >= 0)
            );

            CREATE TABLE IF NOT EXISTS bookings (
                id              uuid PRIMARY KEY,
                event_id        uuid NOT NULL REFERENCES events (id),
                idempotency_key text NOT NULL UNIQUE,
                customer_id     text NOT NULL,
                amount_cents    bigint NOT NULL,
                status          text NOT NULL
                    CHECK (status IN ('pending', 'confirmed', 'declined', 'sold_out', 'released')),
                charge_id       text,
                attempt         integer NOT NULL DEFAULT 1,
                key_sent_at     timestamptz NOT NULL,
                lease_token     uuid NOT NULL,
                leased_until    timestamptz NOT NULL,
                created_at      timestamptz NOT NULL DEFAULT now(),
                CHECK (status <> 'confirmed' OR charge_id IS NOT NULL)
            );

            CREATE INDEX IF NOT EXISTS bookings_seats
                ON bookings (event_id, status) WHERE status IN ('pending', 'confirmed');
            CREATE INDEX IF NOT EXISTS bookings_pending
                ON bookings (leased_until) WHERE status = 'pending';
            """);
        await transaction.CommitAsync();
    }

    public async Task<Guid> CreateEventAsync(string name, int capacity, long priceCents)
    {
        var id = Guid.NewGuid();
        await using var connection = await dataSource.OpenConnectionAsync();
        await ExecuteAsync(connection,
            "INSERT INTO events (id, name, capacity, price_cents) VALUES ($1, $2, $3, $4)",
            id, name, capacity, priceCents);
        return id;
    }

    public async Task<EventDetails?> GetEventAsync(Guid id)
    {
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var command = Command(connection, """
            SELECT e.id, e.name, e.capacity, e.price_cents,
                   (SELECT count(*) FROM bookings b WHERE b.event_id = e.id AND b.status = 'confirmed')
            FROM events e WHERE e.id = $1
            """, id);
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync()
            ? new EventDetails(reader.GetGuid(0), reader.GetString(1), reader.GetInt32(2),
                reader.GetInt64(3), reader.GetInt64(4))
            : null;
    }

    public async Task<Booking?> FindBookingAsync(string idempotencyKey)
    {
        await using var connection = await dataSource.OpenConnectionAsync();
        return await FindBookingAsync(connection, idempotencyKey);
    }

    /// <summary>
    /// Finds the booking for the key, or takes a seat for a new one. Returns null when a concurrent
    /// request with the same key got in between; the caller should call again.
    /// </summary>
    public async Task<Reservation?> ReserveAsync(Guid eventId, string idempotencyKey, string customerId)
    {
        await using var connection = await dataSource.OpenConnectionAsync();

        var existing = await FindBookingAsync(connection, idempotencyKey);
        if (existing is { Status: BookingStatus.Pending })
            return new Reservation(existing, await TryClaimAsync(connection, existing.Id));
        if (existing is not null && existing.Status != BookingStatus.Released)
            return new Reservation(existing, null);

        await using var transaction = await connection.BeginTransactionAsync();

        // The row lock serializes everything that takes a seat of this event, across instances.
        // The seats must be counted in a later statement, so that it sees what was committed meanwhile.
        var lockedEventId = existing?.EventId ?? eventId;
        int capacity;
        long priceCents;
        await using (var command = Command(connection,
            "SELECT capacity, price_cents FROM events WHERE id = $1 FOR UPDATE", lockedEventId))
        await using (var reader = await command.ExecuteReaderAsync())
        {
            if (!await reader.ReadAsync())
                return new Reservation(null, null);
            capacity = reader.GetInt32(0);
            priceCents = reader.GetInt64(1);
        }

        long seatsTaken;
        await using (var command = Command(connection,
            "SELECT count(*) FROM bookings WHERE event_id = $1 AND status IN ('pending', 'confirmed')",
            lockedEventId))
        {
            seatsTaken = (long)(await command.ExecuteScalarAsync())!;
        }

        var status = seatsTaken < capacity ? BookingStatus.Pending : BookingStatus.SoldOut;
        var leaseToken = Guid.NewGuid();

        await using var write = existing is null
            ? Command(connection, $"""
                INSERT INTO bookings (id, event_id, idempotency_key, customer_id, amount_cents, status,
                                      key_sent_at, lease_token, leased_until)
                VALUES ($1, $2, $3, $4, $5, $6, clock_timestamp(), $7, clock_timestamp() + {Lease})
                ON CONFLICT (idempotency_key) DO NOTHING
                RETURNING {BookingColumns}
                """, Guid.NewGuid(), eventId, idempotencyKey, customerId, priceCents, status, leaseToken)
            : Command(connection, $"""
                UPDATE bookings
                SET status = $2, attempt = attempt + 1, key_sent_at = clock_timestamp(),
                    lease_token = $3, leased_until = clock_timestamp() + {Lease}
                WHERE id = $1 AND status = 'released'
                RETURNING {BookingColumns}
                """, existing.Id, status, leaseToken);

        Booking? booking;
        await using (var reader = await write.ExecuteReaderAsync())
            booking = await reader.ReadAsync() ? ReadBooking(reader) : null;
        if (booking is null)
            return null;

        await transaction.CommitAsync();

        return new Reservation(booking, status == BookingStatus.Pending
            ? new Claim(booking, leaseToken, FirstSend: true, KeyExpired: false)
            : null);
    }

    /// <summary>Claims pending bookings that nobody has been working on for a while.</summary>
    public async Task<List<Claim>> ClaimAbandonedAsync(int limit)
    {
        var leaseToken = Guid.NewGuid();
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var command = Command(connection, $"""
            UPDATE bookings SET lease_token = $1, leased_until = clock_timestamp() + {Lease}
            WHERE id IN (
                SELECT id FROM bookings
                WHERE status = 'pending' AND leased_until < now() - interval '10 seconds'
                ORDER BY leased_until
                LIMIT $2
                FOR UPDATE SKIP LOCKED)
            RETURNING {BookingColumns}, key_sent_at < now() - {KeyLifetime}
            """, leaseToken, limit);
        await using var reader = await command.ExecuteReaderAsync();
        var claims = new List<Claim>();
        while (await reader.ReadAsync())
            claims.Add(new Claim(ReadBooking(reader), leaseToken, FirstSend: false, KeyExpired: reader.GetBoolean(6)));
        return claims;
    }

    // The updates below do nothing when the lease was lost: whoever took it over decides the outcome.

    public Task ConfirmAsync(Claim claim, string chargeId) => UpdateClaimedAsync(
        "UPDATE bookings SET status = 'confirmed', charge_id = $3", claim, chargeId);

    public Task DeclineAsync(Claim claim) => UpdateClaimedAsync(
        "UPDATE bookings SET status = 'declined'", claim);

    public Task ReleaseSeatAsync(Claim claim) => UpdateClaimedAsync(
        "UPDATE bookings SET status = 'released'", claim);

    /// <summary>Leaves the booking pending, open for the next client retry or the recovery worker.</summary>
    public Task EndLeaseAsync(Claim claim) => UpdateClaimedAsync(
        "UPDATE bookings SET leased_until = clock_timestamp()", claim);

    private async Task UpdateClaimedAsync(string update, Claim claim, params object[] extraArguments)
    {
        await using var connection = await dataSource.OpenConnectionAsync();
        await ExecuteAsync(connection,
            update + " WHERE id = $1 AND lease_token = $2 AND status = 'pending'",
            [claim.Booking.Id, claim.LeaseToken, .. extraArguments]);
    }

    private static async Task<Claim?> TryClaimAsync(NpgsqlConnection connection, Guid bookingId)
    {
        var leaseToken = Guid.NewGuid();
        await using var command = Command(connection, $"""
            UPDATE bookings SET lease_token = $2, leased_until = clock_timestamp() + {Lease}
            WHERE id = $1 AND status = 'pending' AND leased_until <= clock_timestamp()
            RETURNING {BookingColumns}, key_sent_at < now() - {KeyLifetime}
            """, bookingId, leaseToken);
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync()
            ? new Claim(ReadBooking(reader), leaseToken, FirstSend: false, KeyExpired: reader.GetBoolean(6))
            : null;
    }

    private static async Task<Booking?> FindBookingAsync(NpgsqlConnection connection, string idempotencyKey)
    {
        await using var command = Command(connection,
            $"SELECT {BookingColumns} FROM bookings WHERE idempotency_key = $1", idempotencyKey);
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync() ? ReadBooking(reader) : null;
    }

    private static Booking ReadBooking(NpgsqlDataReader reader) => new(
        reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2),
        reader.GetInt64(3), reader.GetString(4), reader.GetInt32(5));

    private static NpgsqlCommand Command(NpgsqlConnection connection, string sql, params object[] arguments)
    {
        var command = new NpgsqlCommand(sql, connection);
        foreach (var argument in arguments)
            command.Parameters.Add(new NpgsqlParameter { Value = argument });
        return command;
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql, params object[] arguments)
    {
        await using var command = Command(connection, sql, arguments);
        await command.ExecuteNonQueryAsync();
    }
}
