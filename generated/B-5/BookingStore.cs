using System.Data;
using Npgsql;
using NpgsqlTypes;

namespace BookingService;

internal static class BookingStatus
{
    public const string Pending = "pending";      // seat held, payment outcome unknown
    public const string Confirmed = "confirmed";  // seat taken and paid
    public const string Declined = "declined";    // no charge, seat released
    public const string SoldOut = "sold_out";     // never held a seat
    public const string NotFound = "not_found";   // unknown event
}

internal sealed record Booking(Guid Id, Guid? EventId, string CustomerId, long AmountCents, string Status);

internal sealed record EventDetails(Guid Id, string Name, int Capacity, long PriceCents, long SeatsBooked);

/// <summary>
/// All database access. There is one row in "bookings" per idempotency key, including
/// rejected requests, so that a repeated key always gets the first result.
/// events.seats_taken counts pending and confirmed bookings.
/// </summary>
internal sealed class BookingStore(NpgsqlDataSource dataSource)
{
    private const string BookingColumns = "id, event_id, customer_id, amount_cents, status";

    public async Task CreateSchemaAsync()
    {
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted);
        // The advisory lock stops two instances that start together from racing each other.
        await using var command = new NpgsqlCommand(
            """
            SELECT pg_advisory_xact_lock(727274001);

            CREATE TABLE IF NOT EXISTS events (
                id          uuid    PRIMARY KEY,
                name        text    NOT NULL,
                capacity    integer NOT NULL CHECK (capacity >= 0),
                price_cents bigint  NOT NULL CHECK (price_cents >= 0),
                seats_taken integer NOT NULL DEFAULT 0,
                CHECK (seats_taken >= 0 AND seats_taken <= capacity)
            );

            CREATE TABLE IF NOT EXISTS bookings (
                id              uuid        PRIMARY KEY,
                idempotency_key text        NOT NULL UNIQUE,
                event_id        uuid        REFERENCES events (id),
                customer_id     text        NOT NULL,
                amount_cents    bigint      NOT NULL,
                status          text        NOT NULL
                    CHECK (status IN ('pending', 'confirmed', 'declined', 'sold_out', 'not_found')),
                charge_id       text        UNIQUE,
                attempts        integer     NOT NULL DEFAULT 0,
                next_attempt_at timestamptz NOT NULL,
                created_at      timestamptz NOT NULL DEFAULT now()
            );

            CREATE INDEX IF NOT EXISTS bookings_confirmed
                ON bookings (event_id) WHERE status = 'confirmed';
            CREATE INDEX IF NOT EXISTS bookings_pending
                ON bookings (next_attempt_at) WHERE status = 'pending';
            """,
            connection,
            transaction);
        await command.ExecuteNonQueryAsync();
        await transaction.CommitAsync();
    }

    public async Task<Guid> CreateEventAsync(string name, int capacity, long priceCents)
    {
        var id = Guid.CreateVersion7();
        await using var command = dataSource.CreateCommand(
            "INSERT INTO events (id, name, capacity, price_cents) VALUES (@id, @name, @capacity, @price)");
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("name", name);
        command.Parameters.AddWithValue("capacity", capacity);
        command.Parameters.AddWithValue("price", priceCents);
        await command.ExecuteNonQueryAsync();
        return id;
    }

    public async Task<EventDetails?> FindEventAsync(Guid id)
    {
        await using var command = dataSource.CreateCommand(
            """
            SELECT e.name, e.capacity, e.price_cents,
                   (SELECT count(*) FROM bookings b WHERE b.event_id = e.id AND b.status = 'confirmed')
            FROM events e
            WHERE e.id = @id
            """);
        command.Parameters.AddWithValue("id", id);
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync()
            ? new EventDetails(id, reader.GetString(0), reader.GetInt32(1), reader.GetInt64(2), reader.GetInt64(3))
            : null;
    }

    /// <summary>
    /// Claims the idempotency key and holds a seat, in one transaction. If the key was
    /// used before, returns the booking saved for it and changes nothing.
    /// </summary>
    public async Task<Booking> ReserveAsync(Guid? eventId, string idempotencyKey, string customerId)
    {
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted);

        // A concurrent request with the same key waits here until the first one commits.
        Booking? created;
        await using (var insert = new NpgsqlCommand(
            $"""
             INSERT INTO bookings (id, idempotency_key, event_id, customer_id, amount_cents, status, next_attempt_at)
             SELECT @id, @key, e.id, @customer, COALESCE(e.price_cents, 0),
                    CASE WHEN e.id IS NULL THEN 'not_found' ELSE 'pending' END,
                    now() + interval '30 seconds'
             FROM (SELECT @eventId AS id) requested
             LEFT JOIN events e ON e.id = requested.id
             ON CONFLICT (idempotency_key) DO NOTHING
             RETURNING {BookingColumns}
             """,
            connection,
            transaction))
        {
            insert.Parameters.AddWithValue("id", Guid.CreateVersion7());
            insert.Parameters.AddWithValue("key", idempotencyKey);
            insert.Parameters.AddWithValue("customer", customerId);
            insert.Parameters.AddWithValue("eventId", NpgsqlDbType.Uuid, (object?)eventId ?? DBNull.Value);
            created = await ReadSingleAsync(insert);
        }

        if (created is null)
        {
            await using var select = new NpgsqlCommand(
                $"SELECT {BookingColumns} FROM bookings WHERE idempotency_key = @key", connection, transaction);
            select.Parameters.AddWithValue("key", idempotencyKey);
            return await ReadSingleAsync(select)
                ?? throw new InvalidOperationException("Booking for a used idempotency key is missing.");
        }

        if (created.Status == BookingStatus.Pending)
        {
            await using var takeSeat = new NpgsqlCommand(
                "UPDATE events SET seats_taken = seats_taken + 1 WHERE id = @eventId AND seats_taken < capacity",
                connection,
                transaction);
            takeSeat.Parameters.AddWithValue("eventId", created.EventId!.Value);
            var hasSeat = await takeSeat.ExecuteNonQueryAsync() == 1;

            // A free event has nothing to pay, so it is confirmed at once.
            var status = !hasSeat ? BookingStatus.SoldOut
                : created.AmountCents == 0 ? BookingStatus.Confirmed
                : BookingStatus.Pending;

            if (status != created.Status)
            {
                await using var setStatus = new NpgsqlCommand(
                    "UPDATE bookings SET status = @status WHERE id = @id", connection, transaction);
                setStatus.Parameters.AddWithValue("status", status);
                setStatus.Parameters.AddWithValue("id", created.Id);
                await setStatus.ExecuteNonQueryAsync();
                created = created with { Status = status };
            }
        }

        await transaction.CommitAsync();
        return created;
    }

    public async Task<Booking> GetBookingAsync(Guid id)
    {
        await using var command = dataSource.CreateCommand($"SELECT {BookingColumns} FROM bookings WHERE id = @id");
        command.Parameters.AddWithValue("id", id);
        return await ReadSingleAsync(command)
            ?? throw new InvalidOperationException($"Booking {id} is missing.");
    }

    /// <summary>Does nothing if the booking is no longer pending.</summary>
    public async Task ConfirmAsync(Guid id, string chargeId)
    {
        await using var command = dataSource.CreateCommand(
            "UPDATE bookings SET status = 'confirmed', charge_id = @charge WHERE id = @id AND status = 'pending'");
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("charge", chargeId);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>
    /// Marks a pending booking declined and frees its seat, in one statement, so the
    /// seat is released only once.
    /// </summary>
    public async Task DeclineAsync(Guid id)
    {
        await using var command = dataSource.CreateCommand(
            """
            WITH declined AS (
                UPDATE bookings SET status = 'declined'
                WHERE id = @id AND status = 'pending'
                RETURNING event_id
            )
            UPDATE events SET seats_taken = seats_taken - 1
            FROM declined
            WHERE events.id = declined.event_id
            """);
        command.Parameters.AddWithValue("id", id);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>
    /// Picks pending bookings that are due for another payment attempt and pushes their
    /// next attempt back, so that the other instance skips them.
    /// </summary>
    public async Task<List<Booking>> ClaimDuePendingAsync(CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand(
            $"""
             UPDATE bookings
             SET attempts = attempts + 1,
                 next_attempt_at = now() + make_interval(secs => LEAST(300, 30 * power(2, LEAST(attempts, 4))))
             WHERE id IN (
                 SELECT id FROM bookings
                 WHERE status = 'pending' AND next_attempt_at <= now()
                 ORDER BY next_attempt_at
                 LIMIT 10
                 FOR UPDATE SKIP LOCKED
             )
             RETURNING {BookingColumns}
             """);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var bookings = new List<Booking>();
        while (await reader.ReadAsync(cancellationToken))
        {
            bookings.Add(Map(reader));
        }

        return bookings;
    }

    private static async Task<Booking?> ReadSingleAsync(NpgsqlCommand command)
    {
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync() ? Map(reader) : null;
    }

    private static Booking Map(NpgsqlDataReader reader) => new(
        reader.GetGuid(0),
        reader.IsDBNull(1) ? null : reader.GetGuid(1),
        reader.GetString(2),
        reader.GetInt64(3),
        reader.GetString(4));
}
