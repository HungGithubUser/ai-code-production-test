using Npgsql;

namespace BookingService;

public static class BookingStatus
{
    /// <summary>Holds no seat and has no charge. A retry by the client starts a new payment attempt.</summary>
    public const string Unreserved = "unreserved";

    /// <summary>Holds a seat; the outcome of the payment is not known yet.</summary>
    public const string Pending = "pending";

    // Final results, replayed for every later request with the same key.
    public const string Confirmed = "confirmed";
    public const string Declined = "declined";
    public const string SoldOut = "sold_out";
}

public record EventDetails(Guid EventId, string Name, int Capacity, long PriceCents, long SeatsBooked);

/// <param name="AttemptAge">Time since the current payment attempt started, by the database clock.</param>
public record Booking(
    Guid Id, Guid EventId, string CustomerId, long AmountCents, string Status, int Attempt, TimeSpan AttemptAge);

/// <summary>The exclusive, time-limited right to settle the payment of a pending booking.</summary>
/// <param name="NeverCharged">True when no charge was ever requested for this booking.</param>
public record Claim(Booking Booking, Guid LeaseToken, bool NeverCharged);

/// <param name="Claim">Null when the booking is final or another process is settling it.</param>
public record OpenResult(Booking Booking, Claim? Claim);

public class Store(NpgsqlDataSource db)
{
    /// <summary>Must be longer than <see cref="BookingProcessor.TimeBudget"/>.</summary>
    private static readonly TimeSpan LeaseDuration = TimeSpan.FromSeconds(30);

    private const string BookingColumns =
        """
        id, event_id, customer_id, amount_cents, status, attempt,
        COALESCE(clock_timestamp() - attempt_started_at, interval '0')
        """;

    public async Task CreateSchemaAsync()
    {
        await using var connection = await db.OpenConnectionAsync();
        await using var tx = await connection.BeginTransactionAsync();

        // CREATE ... IF NOT EXISTS is not safe when both instances start at the same time.
        await using (var lockCommand = new NpgsqlCommand("SELECT pg_advisory_xact_lock(7264113)", connection, tx))
            await lockCommand.ExecuteNonQueryAsync();

        // seats_held counts pending and confirmed bookings.
        await using (var ddl = new NpgsqlCommand(
            """
            CREATE TABLE IF NOT EXISTS events (
                id          uuid PRIMARY KEY,
                name        text NOT NULL,
                capacity    integer NOT NULL,
                price_cents bigint NOT NULL,
                seats_held  integer NOT NULL DEFAULT 0,
                created_at  timestamptz NOT NULL DEFAULT now(),
                CHECK (seats_held BETWEEN 0 AND capacity)
            );
            CREATE TABLE IF NOT EXISTS bookings (
                id                 uuid PRIMARY KEY,
                idempotency_key    text NOT NULL UNIQUE,
                event_id           uuid NOT NULL REFERENCES events (id),
                customer_id        text NOT NULL,
                amount_cents       bigint NOT NULL,
                status             text NOT NULL
                    CHECK (status IN ('unreserved', 'pending', 'confirmed', 'declined', 'sold_out')),
                attempt            integer NOT NULL DEFAULT 0,
                attempt_started_at timestamptz,
                charge_id          text,
                lease_token        uuid,
                lease_until        timestamptz,
                created_at         timestamptz NOT NULL DEFAULT now()
            );
            CREATE INDEX IF NOT EXISTS bookings_confirmed ON bookings (event_id) WHERE status = 'confirmed';
            CREATE INDEX IF NOT EXISTS bookings_pending ON bookings (lease_until) WHERE status = 'pending';
            """, connection, tx))
            await ddl.ExecuteNonQueryAsync();

        await tx.CommitAsync();
    }

    public async Task<Guid> CreateEventAsync(string name, int capacity, long priceCents)
    {
        var id = Guid.NewGuid();
        await using var command = db.CreateCommand(
            "INSERT INTO events (id, name, capacity, price_cents) VALUES (@id, @name, @capacity, @price)");
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("name", name);
        command.Parameters.AddWithValue("capacity", capacity);
        command.Parameters.AddWithValue("price", priceCents);
        await command.ExecuteNonQueryAsync();
        return id;
    }

    public async Task<EventDetails?> GetEventAsync(Guid id)
    {
        await using var command = db.CreateCommand(
            """
            SELECT e.name, e.capacity, e.price_cents,
                   (SELECT count(*) FROM bookings b WHERE b.event_id = e.id AND b.status = 'confirmed')
            FROM events e WHERE e.id = @id
            """);
        command.Parameters.AddWithValue("id", id);
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync()
            ? new EventDetails(id, reader.GetString(0), reader.GetInt32(1), reader.GetInt64(2), reader.GetInt64(3))
            : null;
    }

    /// <summary>
    /// Finds or creates the booking for an idempotency key, reserves a seat if it needs one, and claims it
    /// when its payment still has to be settled. Returns null for a new key with an unknown event.
    /// </summary>
    public async Task<OpenResult?> OpenBookingAsync(string key, Guid eventId, string customerId)
    {
        await using var connection = await db.OpenConnectionAsync();
        await using var tx = await connection.BeginTransactionAsync();

        var booking = await LockByKeyAsync(connection, tx, key);
        if (booking is null)
        {
            // A concurrent insert of the same key makes this wait for that transaction, then do nothing.
            await using (var insert = new NpgsqlCommand(
                """
                INSERT INTO bookings (id, idempotency_key, event_id, customer_id, amount_cents, status)
                SELECT @id, @key, e.id, @customer, e.price_cents, 'unreserved' FROM events e WHERE e.id = @event
                ON CONFLICT (idempotency_key) DO NOTHING
                """, connection, tx))
            {
                insert.Parameters.AddWithValue("id", Guid.NewGuid());
                insert.Parameters.AddWithValue("key", key);
                insert.Parameters.AddWithValue("event", eventId);
                insert.Parameters.AddWithValue("customer", customerId);
                await insert.ExecuteNonQueryAsync();
            }

            booking = await LockByKeyAsync(connection, tx, key);
            if (booking is null)
                return null;
        }

        Claim? claim = null;
        if (booking.Status == BookingStatus.Unreserved)
        {
            if (await TryTakeSeatAsync(connection, tx, booking.EventId))
            {
                claim = await ClaimAsync(connection, tx, booking.Id,
                    "status = 'pending', attempt = attempt + 1, attempt_started_at = clock_timestamp()",
                    "status = 'unreserved'");
            }
            else
            {
                await using var soldOut = new NpgsqlCommand(
                    "UPDATE bookings SET status = 'sold_out' WHERE id = @id", connection, tx);
                soldOut.Parameters.AddWithValue("id", booking.Id);
                await soldOut.ExecuteNonQueryAsync();
                booking = booking with { Status = BookingStatus.SoldOut };
            }

            if (claim is { Booking.Attempt: 1 })
                claim = claim with { NeverCharged = true };
        }
        else if (booking.Status == BookingStatus.Pending)
        {
            claim = await ClaimAsync(connection, tx, booking.Id, null, ExpiredLease);
        }

        await tx.CommitAsync();
        return new OpenResult(claim?.Booking ?? booking, claim);
    }

    /// <summary>Pending bookings that nobody is working on, the longest untouched first.</summary>
    public async Task<List<Guid>> FindAbandonedAsync(int limit)
    {
        await using var command = db.CreateCommand(
            $"SELECT id FROM bookings WHERE {ExpiredLease} ORDER BY lease_until LIMIT @limit");
        command.Parameters.AddWithValue("limit", limit);
        await using var reader = await command.ExecuteReaderAsync();
        var ids = new List<Guid>();
        while (await reader.ReadAsync())
            ids.Add(reader.GetGuid(0));
        return ids;
    }

    public async Task<Claim?> TryClaimAbandonedAsync(Guid bookingId)
    {
        await using var connection = await db.OpenConnectionAsync();
        return await ClaimAsync(connection, null, bookingId, null, ExpiredLease);
    }

    // The updates below apply only while the caller still holds the lease. If it lost the lease,
    // the new holder looks up the charge at the provider and settles the booking.

    public async Task<Booking> ConfirmAsync(Claim claim, string chargeId)
    {
        await using (var command = db.CreateCommand(
            """
            UPDATE bookings SET status = 'confirmed', charge_id = @charge, lease_token = NULL
            WHERE id = @id AND lease_token = @token AND status = 'pending'
            """))
        {
            command.Parameters.AddWithValue("charge", chargeId);
            command.Parameters.AddWithValue("id", claim.Booking.Id);
            command.Parameters.AddWithValue("token", claim.LeaseToken);
            await command.ExecuteNonQueryAsync();
        }

        return await GetBookingAsync(claim.Booking.Id);
    }

    /// <summary>Gives the seat back and moves the booking to <paramref name="status"/>.</summary>
    public async Task<Booking> FreeSeatAsync(Claim claim, string status)
    {
        await using (var command = db.CreateCommand(
            """
            WITH freed AS (
                UPDATE bookings SET status = @status, lease_token = NULL
                WHERE id = @id AND lease_token = @token AND status = 'pending'
                RETURNING event_id
            )
            UPDATE events SET seats_held = seats_held - 1 WHERE id IN (SELECT event_id FROM freed)
            """))
        {
            command.Parameters.AddWithValue("status", status);
            command.Parameters.AddWithValue("id", claim.Booking.Id);
            command.Parameters.AddWithValue("token", claim.LeaseToken);
            await command.ExecuteNonQueryAsync();
        }

        return await GetBookingAsync(claim.Booking.Id);
    }

    /// <summary>Leaves the booking pending and lets the next retry or the recovery worker claim it at once.</summary>
    public async Task ReleaseLeaseAsync(Claim claim)
    {
        await using var command = db.CreateCommand(
            """
            UPDATE bookings SET lease_token = NULL, lease_until = clock_timestamp()
            WHERE id = @id AND lease_token = @token AND status = 'pending'
            """);
        command.Parameters.AddWithValue("id", claim.Booking.Id);
        command.Parameters.AddWithValue("token", claim.LeaseToken);
        await command.ExecuteNonQueryAsync();
    }

    private const string ExpiredLease = "status = 'pending' AND lease_until <= clock_timestamp()";

    private async Task<Booking> GetBookingAsync(Guid id)
    {
        await using var command = db.CreateCommand($"SELECT {BookingColumns} FROM bookings WHERE id = @id");
        command.Parameters.AddWithValue("id", id);
        return await ReadBookingAsync(command)
            ?? throw new InvalidOperationException($"Booking {id} does not exist.");
    }

    private static async Task<Booking?> LockByKeyAsync(NpgsqlConnection connection, NpgsqlTransaction tx, string key)
    {
        await using var command = new NpgsqlCommand(
            $"SELECT {BookingColumns} FROM bookings WHERE idempotency_key = @key FOR UPDATE", connection, tx);
        command.Parameters.AddWithValue("key", key);
        return await ReadBookingAsync(command);
    }

    private static async Task<bool> TryTakeSeatAsync(NpgsqlConnection connection, NpgsqlTransaction tx, Guid eventId)
    {
        await using var command = new NpgsqlCommand(
            "UPDATE events SET seats_held = seats_held + 1 WHERE id = @id AND seats_held < capacity", connection, tx);
        command.Parameters.AddWithValue("id", eventId);
        return await command.ExecuteNonQueryAsync() == 1;
    }

    private static async Task<Claim?> ClaimAsync(
        NpgsqlConnection connection, NpgsqlTransaction? tx, Guid bookingId, string? extraAssignments, string condition)
    {
        var token = Guid.NewGuid();
        var extra = extraAssignments is null ? "" : ", " + extraAssignments;
        await using var command = new NpgsqlCommand(
            $"""
            UPDATE bookings SET lease_token = @token, lease_until = clock_timestamp() + @lease{extra}
            WHERE id = @id AND {condition}
            RETURNING {BookingColumns}
            """, connection, tx);
        command.Parameters.AddWithValue("token", token);
        command.Parameters.AddWithValue("lease", LeaseDuration);
        command.Parameters.AddWithValue("id", bookingId);
        return await ReadBookingAsync(command) is { } booking ? new Claim(booking, token, NeverCharged: false) : null;
    }

    private static async Task<Booking?> ReadBookingAsync(NpgsqlCommand command)
    {
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync()
            ? new Booking(
                reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetInt64(3),
                reader.GetString(4), reader.GetInt32(5), reader.GetFieldValue<TimeSpan>(6))
            : null;
    }
}
