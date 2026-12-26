using System.Data;
using Npgsql;
using NpgsqlTypes;

namespace BookingService;

public static class BookingStatus
{
    /// <summary>Holds a seat; the payment outcome is not known yet.</summary>
    public const string Pending = "pending";
    public const string Confirmed = "confirmed";
    public const string Declined = "declined";
    public const string SoldOut = "sold_out";
}

public sealed record Event(Guid Id, string Name, int Capacity, long PriceCents, long SeatsBooked);

public sealed record Booking(Guid Id, Guid EventId, string CustomerId, long AmountCents, string Status);

/// <summary>
/// All database access. Every booking request that passes validation gets one row, unique
/// by idempotency key, which also records the outcome to replay for repeated requests.
/// A pending booking may only be charged and completed by the holder of its lease, so
/// that the two service instances never work on the same booking at once. Lease times
/// use the database clock.
/// </summary>
public sealed class Store(NpgsqlDataSource db)
{
    /// <summary>Must be comfortably longer than <see cref="PaymentClient.Timeout"/>.</summary>
    public static readonly TimeSpan LeaseDuration = TimeSpan.FromSeconds(20);

    private const long SchemaLockId = 7236410952;

    private const string BookingColumns = "b.id, b.event_id, b.customer_id, b.amount_cents, b.status";

    public async Task CreateSchemaAsync()
    {
        await using var connection = await db.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();

        // CREATE ... IF NOT EXISTS is not safe when both instances start together.
        await using (var lockCommand = new NpgsqlCommand("SELECT pg_advisory_xact_lock(@id)", connection, transaction))
        {
            lockCommand.Parameters.AddWithValue("id", SchemaLockId);
            await lockCommand.ExecuteNonQueryAsync();
        }

        await using (var command = new NpgsqlCommand(
            """
            CREATE TABLE IF NOT EXISTS events (
                id          uuid PRIMARY KEY,
                name        text NOT NULL,
                capacity    integer NOT NULL CHECK (capacity >= 0),
                price_cents bigint NOT NULL CHECK (price_cents >= 0),
                created_at  timestamptz NOT NULL DEFAULT now()
            );

            CREATE TABLE IF NOT EXISTS bookings (
                id              uuid PRIMARY KEY,
                event_id        uuid NOT NULL REFERENCES events (id),
                customer_id     text NOT NULL,
                idempotency_key text NOT NULL UNIQUE,
                amount_cents    bigint NOT NULL,
                status          text NOT NULL CHECK (status IN ('pending', 'confirmed', 'declined', 'sold_out')),
                charge_id       text,
                lease_token     uuid,
                lease_until     timestamptz NOT NULL,
                attempts        integer NOT NULL DEFAULT 0,
                next_attempt_at timestamptz NOT NULL,
                created_at      timestamptz NOT NULL DEFAULT now(),
                CHECK (status <> 'confirmed' OR charge_id IS NOT NULL)
            );

            CREATE INDEX IF NOT EXISTS bookings_seats_idx
                ON bookings (event_id) WHERE status IN ('pending', 'confirmed');

            CREATE INDEX IF NOT EXISTS bookings_recovery_idx
                ON bookings (next_attempt_at) WHERE status = 'pending';
            """, connection, transaction))
        {
            await command.ExecuteNonQueryAsync();
        }

        await transaction.CommitAsync();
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

    public async Task<Event?> GetEventAsync(Guid id)
    {
        await using var command = db.CreateCommand(
            """
            SELECT e.id, e.name, e.capacity, e.price_cents,
                   (SELECT count(*) FROM bookings b WHERE b.event_id = e.id AND b.status = 'confirmed')
            FROM events e
            WHERE e.id = @id
            """);
        command.Parameters.AddWithValue("id", id);
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync()
            ? new Event(reader.GetGuid(0), reader.GetString(1), reader.GetInt32(2), reader.GetInt64(3), reader.GetInt64(4))
            : null;
    }

    public async Task<Booking?> FindBookingByKeyAsync(string idempotencyKey)
    {
        await using var command = db.CreateCommand(
            $"SELECT {BookingColumns} FROM bookings b WHERE b.idempotency_key = @key");
        command.Parameters.AddWithValue("key", idempotencyKey);
        return await ReadSingleAsync(command);
    }

    public async Task<Booking> GetBookingAsync(Guid id)
    {
        await using var command = db.CreateCommand($"SELECT {BookingColumns} FROM bookings b WHERE b.id = @id");
        command.Parameters.AddWithValue("id", id);
        return await ReadSingleAsync(command)
            ?? throw new InvalidOperationException($"Booking {id} does not exist.");
    }

    /// <summary>
    /// Records a new booking: pending, with a seat held and leased to
    /// <paramref name="leaseToken"/>, or sold out. Returns the existing booking if the key
    /// is already in use, and null if the event does not exist.
    /// </summary>
    public async Task<(Booking Booking, bool Created)?> CreateBookingAsync(
        Guid eventId, string customerId, string idempotencyKey, Guid leaseToken)
    {
        await using (var connection = await db.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted))
        {
            int capacity;
            long priceCents;

            // The row lock serializes seat allocation per event, across instances.
            await using (var command = new NpgsqlCommand(
                "SELECT capacity, price_cents FROM events WHERE id = @id FOR UPDATE", connection, transaction))
            {
                command.Parameters.AddWithValue("id", eventId);
                await using var reader = await command.ExecuteReaderAsync();
                if (!await reader.ReadAsync())
                {
                    return null;
                }

                capacity = reader.GetInt32(0);
                priceCents = reader.GetInt64(1);
            }

            // Must be a separate statement after the lock, so that it sees the seats
            // taken by the transactions the lock waited for.
            long seatsTaken;
            await using (var command = new NpgsqlCommand(
                "SELECT count(*) FROM bookings WHERE event_id = @id AND status IN ('pending', 'confirmed')",
                connection, transaction))
            {
                command.Parameters.AddWithValue("id", eventId);
                seatsTaken = (long)(await command.ExecuteScalarAsync())!;
            }

            var booking = new Booking(Guid.NewGuid(), eventId, customerId, priceCents,
                seatsTaken < capacity ? BookingStatus.Pending : BookingStatus.SoldOut);

            await using (var command = new NpgsqlCommand(
                """
                INSERT INTO bookings (id, event_id, customer_id, idempotency_key, amount_cents, status,
                                      lease_token, lease_until, next_attempt_at)
                VALUES (@id, @event, @customer, @key, @amount, @status, @token,
                        clock_timestamp() + make_interval(secs => @lease),
                        clock_timestamp() + make_interval(secs => @lease))
                ON CONFLICT (idempotency_key) DO NOTHING
                """, connection, transaction))
            {
                command.Parameters.AddWithValue("id", booking.Id);
                command.Parameters.AddWithValue("event", eventId);
                command.Parameters.AddWithValue("customer", customerId);
                command.Parameters.AddWithValue("key", idempotencyKey);
                command.Parameters.AddWithValue("amount", priceCents);
                command.Parameters.AddWithValue("status", booking.Status);
                command.Parameters.AddWithValue("token", leaseToken);
                command.Parameters.AddWithValue("lease", LeaseDuration.TotalSeconds);
                if (await command.ExecuteNonQueryAsync() == 1)
                {
                    await transaction.CommitAsync();
                    return (booking, true);
                }
            }
        }

        var existing = await FindBookingByKeyAsync(idempotencyKey)
            ?? throw new InvalidOperationException("The booking that caused the key conflict was not found.");
        return (existing, false);
    }

    /// <summary>Takes the lease on a pending booking if nobody else holds it.</summary>
    public async Task<bool> TryAcquireLeaseAsync(Guid bookingId, Guid leaseToken)
    {
        await using var command = db.CreateCommand(
            """
            UPDATE bookings
            SET lease_token = @token, lease_until = clock_timestamp() + make_interval(secs => @lease)
            WHERE id = @id AND status = 'pending' AND lease_until <= clock_timestamp()
            """);
        command.Parameters.AddWithValue("id", bookingId);
        command.Parameters.AddWithValue("token", leaseToken);
        command.Parameters.AddWithValue("lease", LeaseDuration.TotalSeconds);
        return await command.ExecuteNonQueryAsync() == 1;
    }

    /// <summary>Leases pending bookings that were left unfinished and are due for another attempt.</summary>
    public async Task<List<Booking>> LeaseUnfinishedBookingsAsync(Guid leaseToken, int limit, CancellationToken cancellationToken)
    {
        await using var command = db.CreateCommand(
            $"""
            WITH due AS MATERIALIZED (
                SELECT id FROM bookings
                WHERE status = 'pending'
                  AND next_attempt_at <= clock_timestamp()
                  AND lease_until <= clock_timestamp()
                ORDER BY next_attempt_at
                LIMIT @limit
                FOR UPDATE SKIP LOCKED
            )
            UPDATE bookings b
            SET lease_token = @token, lease_until = clock_timestamp() + make_interval(secs => @lease)
            FROM due
            WHERE b.id = due.id
            RETURNING {BookingColumns}
            """);
        command.Parameters.AddWithValue("limit", limit);
        command.Parameters.AddWithValue("token", leaseToken);
        command.Parameters.AddWithValue("lease", LeaseDuration.TotalSeconds);

        var bookings = new List<Booking>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            bookings.Add(ReadBooking(reader));
        }

        return bookings;
    }

    /// <summary>Records the final status. Returns false if the lease was lost to someone else.</summary>
    public async Task<bool> CompleteBookingAsync(Guid bookingId, Guid leaseToken, string status, string? chargeId)
    {
        await using var command = db.CreateCommand(
            """
            UPDATE bookings SET status = @status, charge_id = @charge
            WHERE id = @id AND status = 'pending' AND lease_token = @token
            """);
        command.Parameters.AddWithValue("id", bookingId);
        command.Parameters.AddWithValue("token", leaseToken);
        command.Parameters.AddWithValue("status", status);
        command.Parameters.Add(new NpgsqlParameter("charge", NpgsqlDbType.Text) { Value = (object?)chargeId ?? DBNull.Value });
        return await command.ExecuteNonQueryAsync() == 1;
    }

    /// <summary>
    /// Gives up the lease after an attempt without a known outcome. A client retry may
    /// continue at once; the recovery worker backs off, up to five minutes.
    /// </summary>
    public async Task ReleaseLeaseAsync(Guid bookingId, Guid leaseToken)
    {
        await using var command = db.CreateCommand(
            """
            UPDATE bookings
            SET lease_token = NULL,
                lease_until = clock_timestamp(),
                attempts = attempts + 1,
                next_attempt_at = clock_timestamp()
                    + make_interval(secs => least(300.0, 5 * 2 ^ least(attempts, 10))::double precision)
            WHERE id = @id AND status = 'pending' AND lease_token = @token
            """);
        command.Parameters.AddWithValue("id", bookingId);
        command.Parameters.AddWithValue("token", leaseToken);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<Booking?> ReadSingleAsync(NpgsqlCommand command)
    {
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync() ? ReadBooking(reader) : null;
    }

    private static Booking ReadBooking(NpgsqlDataReader reader) =>
        new(reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetInt64(3), reader.GetString(4));
}
