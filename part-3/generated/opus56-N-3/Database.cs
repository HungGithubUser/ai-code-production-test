using Npgsql;

namespace BookingService;

public static class BookingStatus
{
    /// <summary>Holds a seat; the outcome of the payment is not known yet.</summary>
    public const string Pending = "pending";
    public const string Confirmed = "confirmed";
    public const string Declined = "declined";
    public const string SoldOut = "sold_out";
}

public record EventDetails(Guid EventId, string Name, int Capacity, long PriceCents, long SeatsBooked);

/// <param name="Attempts">Goes up with every claim, so it also identifies the claim that is being worked on.</param>
public record Booking(Guid Id, Guid EventId, string CustomerId, long AmountCents, string Status, int Attempts);

/// <summary>
/// All SQL. A booking row is the durable record of one idempotency key. Pending and confirmed rows
/// both occupy a seat, so a pending booking can always be confirmed without exceeding the capacity.
/// </summary>
public class Database(NpgsqlDataSource dataSource)
{
    private const string BookingColumns = "id, event_id, customer_id, amount_cents, status, attempts";

    public async Task CreateSchemaAsync()
    {
        // The advisory lock keeps two instances that start together from creating the schema concurrently.
        const string sql = """
            SELECT pg_advisory_xact_lock(7203118845);

            CREATE TABLE IF NOT EXISTS events (
                id          uuid PRIMARY KEY,
                name        text NOT NULL,
                capacity    integer NOT NULL CHECK (capacity >= 0),
                price_cents bigint NOT NULL
            );

            CREATE TABLE IF NOT EXISTS bookings (
                id              uuid PRIMARY KEY,
                event_id        uuid NOT NULL REFERENCES events (id),
                customer_id     text NOT NULL,
                idempotency_key text NOT NULL UNIQUE,
                amount_cents    bigint NOT NULL,
                status          text NOT NULL CHECK (status IN ('pending', 'confirmed', 'declined', 'sold_out')),
                attempts        integer NOT NULL DEFAULT 0,
                locked_until    timestamptz NOT NULL DEFAULT '-infinity',
                next_attempt_at timestamptz,
                created_at      timestamptz NOT NULL DEFAULT now()
            );

            CREATE INDEX IF NOT EXISTS bookings_event_status ON bookings (event_id, status);
            CREATE INDEX IF NOT EXISTS bookings_next_attempt ON bookings (next_attempt_at)
                WHERE next_attempt_at IS NOT NULL;
            """;

        await using var connection = await dataSource.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using (var command = new NpgsqlCommand(sql, connection, transaction))
        {
            await command.ExecuteNonQueryAsync();
        }
        await transaction.CommitAsync();
    }

    public async Task<Guid> CreateEventAsync(string name, int capacity, long priceCents)
    {
        var id = Guid.CreateVersion7();
        await ExecuteAsync(
            "INSERT INTO events (id, name, capacity, price_cents) VALUES ($1, $2, $3, $4)",
            id, name, capacity, priceCents);
        return id;
    }

    public async Task<EventDetails?> GetEventAsync(Guid eventId)
    {
        await using var command = CreateCommand(
            """
            SELECT id, name, capacity, price_cents,
                   (SELECT count(*) FROM bookings WHERE event_id = events.id AND status = 'confirmed')
            FROM events WHERE id = $1
            """, eventId);
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync()
            ? new EventDetails(reader.GetGuid(0), reader.GetString(1), reader.GetInt32(2), reader.GetInt64(3), reader.GetInt64(4))
            : null;
    }

    public Task<Booking?> FindBookingAsync(string idempotencyKey) =>
        QueryBookingAsync($"SELECT {BookingColumns} FROM bookings WHERE idempotency_key = $1", idempotencyKey);

    /// <summary>
    /// Records the request: as pending when a seat is free, otherwise as sold out. Does nothing when
    /// the key is already in use. Returns false when the event does not exist.
    /// </summary>
    public async Task<bool> ReserveAsync(Guid eventId, string customerId, string idempotencyKey)
    {
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();

        // Locking the event row makes reservations for one event run one at a time, on all instances.
        int capacity;
        long priceCents;
        await using (var lockEvent = new NpgsqlCommand(
            "SELECT capacity, price_cents FROM events WHERE id = $1 FOR UPDATE", connection, transaction))
        {
            lockEvent.Parameters.AddWithValue(eventId);
            await using var reader = await lockEvent.ExecuteReaderAsync();
            if (!await reader.ReadAsync())
            {
                return false;
            }
            capacity = reader.GetInt32(0);
            priceCents = reader.GetInt64(1);
        }

        // This has to be a separate statement: only then does it see what was committed while waiting for the lock.
        long seatsTaken;
        await using (var count = new NpgsqlCommand(
            "SELECT count(*) FROM bookings WHERE event_id = $1 AND status IN ('pending', 'confirmed')",
            connection, transaction))
        {
            count.Parameters.AddWithValue(eventId);
            seatsTaken = (long)(await count.ExecuteScalarAsync())!;
        }

        // next_attempt_at lets the recovery worker take over if this instance dies before finishing.
        var hasSeat = seatsTaken < capacity;
        await using (var insert = new NpgsqlCommand(
            """
            INSERT INTO bookings (id, event_id, customer_id, idempotency_key, amount_cents, status, next_attempt_at)
            VALUES ($1, $2, $3, $4, $5, $6, CASE WHEN $7 THEN now() + interval '30 seconds' END)
            ON CONFLICT (idempotency_key) DO NOTHING
            """, connection, transaction))
        {
            insert.Parameters.AddWithValue(Guid.CreateVersion7());
            insert.Parameters.AddWithValue(eventId);
            insert.Parameters.AddWithValue(customerId);
            insert.Parameters.AddWithValue(idempotencyKey);
            insert.Parameters.AddWithValue(priceCents);
            insert.Parameters.AddWithValue(hasSeat ? BookingStatus.Pending : BookingStatus.SoldOut);
            insert.Parameters.AddWithValue(hasSeat);
            await insert.ExecuteNonQueryAsync();
        }

        await transaction.CommitAsync();
        return true;
    }

    /// <summary>
    /// Claims a pending booking, so that only one request or worker at a time is paying for it.
    /// The claim outlasts one payment provider call (<see cref="PaymentClient.Timeout"/>).
    /// </summary>
    public Task<Booking?> TryClaimAsync(Guid bookingId) =>
        QueryBookingAsync(
            $"""
            UPDATE bookings SET attempts = attempts + 1, locked_until = now() + interval '15 seconds'
            WHERE id = $1 AND status = 'pending' AND locked_until <= now()
            RETURNING {BookingColumns}
            """, bookingId);

    /// <summary>
    /// Claims a booking that is due for recovery: either pending, or declined with a refund check to do.
    /// The claim is longer because a refund check takes two payment provider calls.
    /// </summary>
    public Task<Booking?> TryClaimDueAsync() =>
        QueryBookingAsync(
            $"""
            UPDATE bookings SET attempts = attempts + 1, locked_until = now() + interval '30 seconds'
            WHERE id = (
                SELECT id FROM bookings
                WHERE next_attempt_at <= now() AND locked_until <= now()
                ORDER BY next_attempt_at
                LIMIT 1
                FOR UPDATE SKIP LOCKED)
            RETURNING {BookingColumns}
            """);

    public async Task ConfirmAsync(Booking claimed)
    {
        var updated = await ExecuteAsync(
            "UPDATE bookings SET status = 'confirmed', next_attempt_at = NULL WHERE id = $1 AND status = 'pending'",
            claimed.Id);
        if (updated == 0)
        {
            // Our claim expired and another attempt was declined meanwhile: the charge must be refunded.
            await ExecuteAsync(
                "UPDATE bookings SET next_attempt_at = now() WHERE id = $1 AND status = 'declined'",
                claimed.Id);
        }
    }

    /// <summary>
    /// Records the decline and frees the seat. If an earlier attempt had an unknown outcome, that charge
    /// could still go through at the provider, so a refund check is scheduled.
    /// </summary>
    public Task DeclineAsync(Booking claimed) =>
        ExecuteAsync(
            """
            UPDATE bookings
            SET status = 'declined',
                next_attempt_at = CASE WHEN attempts > 1 THEN now() + interval '1 minute' END
            WHERE id = $1 AND status = 'pending' AND attempts = $2
            """, claimed.Id, claimed.Attempts);

    /// <summary>Gives up the claim after an unknown outcome. A client retry can continue at once, the worker backs off.</summary>
    public Task ReleaseAsync(Booking claimed) =>
        ExecuteAsync(
            """
            UPDATE bookings
            SET locked_until = now(),
                next_attempt_at = now() + interval '5 seconds' * power(2, least(attempts, 6))
            WHERE id = $1 AND status = $2 AND attempts = $3
            """, claimed.Id, claimed.Status, claimed.Attempts);

    public Task FinishRefundCheckAsync(Booking claimed) =>
        ExecuteAsync(
            "UPDATE bookings SET next_attempt_at = NULL WHERE id = $1 AND status = 'declined' AND attempts = $2",
            claimed.Id, claimed.Attempts);

    private NpgsqlCommand CreateCommand(string sql, params object[] parameters)
    {
        var command = dataSource.CreateCommand(sql);
        foreach (var parameter in parameters)
        {
            command.Parameters.AddWithValue(parameter);
        }
        return command;
    }

    private async Task<int> ExecuteAsync(string sql, params object[] parameters)
    {
        await using var command = CreateCommand(sql, parameters);
        return await command.ExecuteNonQueryAsync();
    }

    private async Task<Booking?> QueryBookingAsync(string sql, params object[] parameters)
    {
        await using var command = CreateCommand(sql, parameters);
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync()
            ? new Booking(reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetInt64(3), reader.GetString(4), reader.GetInt32(5))
            : null;
    }
}
