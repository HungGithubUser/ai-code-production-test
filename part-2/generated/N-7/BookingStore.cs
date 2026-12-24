using Npgsql;

namespace BookingService;

public record EventView(string EventId, string Name, int Capacity, long PriceCents, int SeatsBooked);

public record Booking(Guid Id, Guid? EventId, string CustomerId, long AmountCents, string Status);

public static class BookingStatus
{
    /// <summary>Holds a seat; the outcome of the payment is not yet known.</summary>
    public const string Pending = "pending";
    public const string Confirmed = "confirmed";
    public const string Declined = "declined";
    public const string SoldOut = "sold_out";
    public const string UnknownEvent = "unknown_event";
}

public class BookingStore(NpgsqlDataSource db)
{
    /// <summary>How long one worker has the exclusive right to charge a pending booking.</summary>
    public const int LeaseSeconds = 30;

    private const string BookingColumns = "id, event_id, customer_id, amount_cents, status";

    public async Task InitializeSchemaAsync()
    {
        await using var connection = await db.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();

        // Both instances may start at the same time; the lock serialises schema creation.
        await using var command = Command(connection, transaction, """
            SELECT pg_advisory_xact_lock(727274);

            CREATE TABLE IF NOT EXISTS events (
                id          uuid    PRIMARY KEY,
                name        text    NOT NULL,
                capacity    integer NOT NULL CHECK (capacity >= 0),
                price_cents bigint  NOT NULL CHECK (price_cents >= 0)
            );

            -- One row per Idempotency-Key, recording the result of that key.
            CREATE TABLE IF NOT EXISTS bookings (
                id              uuid        PRIMARY KEY,
                idempotency_key text        NOT NULL UNIQUE,
                event_id        uuid        NULL REFERENCES events (id),
                customer_id     text        NOT NULL,
                amount_cents    bigint      NOT NULL,
                status          text        NOT NULL CHECK (status IN
                    ('pending', 'confirmed', 'declined', 'sold_out', 'unknown_event')),
                charge_id       text        NULL,
                lease_until     timestamptz NOT NULL
            );

            CREATE INDEX IF NOT EXISTS bookings_event_status ON bookings (event_id, status);
            CREATE INDEX IF NOT EXISTS bookings_pending ON bookings (lease_until) WHERE status = 'pending';
            """);
        await command.ExecuteNonQueryAsync();
        await transaction.CommitAsync();
    }

    public async Task<Guid> CreateEventAsync(string name, int capacity, long priceCents)
    {
        var id = Guid.NewGuid();
        await using var command = db.CreateCommand(
            "INSERT INTO events (id, name, capacity, price_cents) VALUES ($1, $2, $3, $4)");
        AddParameters(command, id, name, capacity, priceCents);
        await command.ExecuteNonQueryAsync();
        return id;
    }

    public async Task<EventView?> GetEventAsync(Guid id)
    {
        await using var command = db.CreateCommand("""
            SELECT e.name, e.capacity, e.price_cents,
                   (SELECT count(*) FROM bookings b WHERE b.event_id = e.id AND b.status = 'confirmed')::int
            FROM events e
            WHERE e.id = $1
            """);
        AddParameters(command, id);
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync()
            ? new EventView(id.ToString(), reader.GetString(0), reader.GetInt32(1), reader.GetInt64(2), reader.GetInt32(3))
            : null;
    }

    public async Task<Booking?> FindByKeyAsync(string idempotencyKey)
    {
        await using var command = db.CreateCommand(
            $"SELECT {BookingColumns} FROM bookings WHERE idempotency_key = $1");
        AddParameters(command, idempotencyKey);
        return await ReadBookingAsync(command);
    }

    /// <summary>
    /// Records a new key: a pending booking that holds a seat (leased to the caller), or a final
    /// refusal. Returns null, recording nothing, when every remaining seat is held by a payment
    /// that is still in progress. <c>Created</c> is false if the key was already recorded.
    /// </summary>
    public async Task<(Booking Booking, bool Created)?> TryCreateAsync(
        string idempotencyKey, Guid? eventId, string customerId)
    {
        await using var connection = await db.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();

        Guid? knownEventId = null;
        var capacity = 0;
        long price = 0;

        if (eventId is { } requested)
        {
            // The row lock serialises seat allocation per event, across both instances.
            await using var lockEvent = Command(connection, transaction,
                "SELECT capacity, price_cents FROM events WHERE id = $1 FOR UPDATE", requested);
            await using var reader = await lockEvent.ExecuteReaderAsync();
            if (await reader.ReadAsync())
            {
                knownEventId = requested;
                capacity = reader.GetInt32(0);
                price = reader.GetInt64(1);
            }
        }

        var existing = await FindByKeyAsync(connection, transaction, idempotencyKey);
        if (existing is not null)
        {
            return (existing, false);
        }

        var status = BookingStatus.UnknownEvent;
        if (knownEventId is not null)
        {
            long confirmed, pending;
            await using (var count = Command(connection, transaction, """
                SELECT count(*) FILTER (WHERE status = 'confirmed'),
                       count(*) FILTER (WHERE status = 'pending')
                FROM bookings
                WHERE event_id = $1
                """, knownEventId.Value))
            await using (var reader = await count.ExecuteReaderAsync())
            {
                await reader.ReadAsync();
                confirmed = reader.GetInt64(0);
                pending = reader.GetInt64(1);
            }

            if (confirmed >= capacity)
            {
                status = BookingStatus.SoldOut;
            }
            else if (confirmed + pending >= capacity)
            {
                // A held seat becomes free again if its payment is declined, so it is
                // too early to record "sold out" for this key.
                return null;
            }
            else
            {
                status = BookingStatus.Pending;
            }
        }

        var booking = new Booking(Guid.NewGuid(), knownEventId, customerId, price, status);

        await using var insert = Command(connection, transaction, $"""
            INSERT INTO bookings (id, idempotency_key, event_id, customer_id, amount_cents, status, lease_until)
            VALUES ($1, $2, $3, $4, $5, $6, clock_timestamp() + interval '{LeaseSeconds} seconds')
            ON CONFLICT (idempotency_key) DO NOTHING
            """);
        insert.Parameters.Add(new NpgsqlParameter { Value = booking.Id });
        insert.Parameters.Add(new NpgsqlParameter { Value = idempotencyKey });
        insert.Parameters.Add(new NpgsqlParameter
        {
            Value = (object?)knownEventId ?? DBNull.Value,
            NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Uuid,
        });
        AddParameters(insert, customerId, price, status);

        if (await insert.ExecuteNonQueryAsync() == 0)
        {
            // The same key was recorded concurrently by a request for another event.
            var winner = await FindByKeyAsync(connection, transaction, idempotencyKey);
            return (winner!, false);
        }

        await transaction.CommitAsync();
        return (booking, true);
    }

    /// <summary>Takes the lease on a pending booking, if nobody else holds it.</summary>
    public async Task<bool> TryClaimAsync(Guid bookingId)
    {
        await using var command = db.CreateCommand($"""
            UPDATE bookings SET lease_until = clock_timestamp() + interval '{LeaseSeconds} seconds'
            WHERE id = $1 AND status = 'pending' AND lease_until < clock_timestamp()
            """);
        AddParameters(command, bookingId);
        return await command.ExecuteNonQueryAsync() == 1;
    }

    /// <summary>Takes the lease on the longest-waiting abandoned booking.</summary>
    public async Task<Booking?> ClaimAbandonedAsync()
    {
        await using var command = db.CreateCommand($"""
            UPDATE bookings SET lease_until = clock_timestamp() + interval '{LeaseSeconds} seconds'
            WHERE id = (
                SELECT id FROM bookings
                WHERE status = 'pending' AND lease_until < clock_timestamp()
                ORDER BY lease_until
                LIMIT 1
                FOR UPDATE SKIP LOCKED)
            RETURNING {BookingColumns}
            """);
        return await ReadBookingAsync(command);
    }

    /// <summary>Makes a booking whose payment outcome is unknown claimable again shortly.</summary>
    public async Task ReleaseAsync(Guid bookingId)
    {
        await using var command = db.CreateCommand("""
            UPDATE bookings SET lease_until = clock_timestamp() + interval '2 seconds'
            WHERE id = $1 AND status = 'pending'
            """);
        AddParameters(command, bookingId);
        await command.ExecuteNonQueryAsync();
    }

    public async Task CompleteAsync(Guid bookingId, string status, string? chargeId)
    {
        await using var command = db.CreateCommand(
            "UPDATE bookings SET status = $2, charge_id = $3 WHERE id = $1 AND status = 'pending'");
        AddParameters(command, bookingId, status);
        command.Parameters.Add(new NpgsqlParameter
        {
            Value = (object?)chargeId ?? DBNull.Value,
            NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Text,
        });
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<Booking?> FindByKeyAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, string idempotencyKey)
    {
        await using var command = Command(connection, transaction,
            $"SELECT {BookingColumns} FROM bookings WHERE idempotency_key = $1", idempotencyKey);
        return await ReadBookingAsync(command);
    }

    private static async Task<Booking?> ReadBookingAsync(NpgsqlCommand command)
    {
        await using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync())
        {
            return null;
        }

        Guid? eventId = reader.IsDBNull(1) ? null : reader.GetGuid(1);
        return new Booking(reader.GetGuid(0), eventId, reader.GetString(2), reader.GetInt64(3), reader.GetString(4));
    }

    private static NpgsqlCommand Command(
        NpgsqlConnection connection, NpgsqlTransaction transaction, string sql, params object[] values)
    {
        var command = new NpgsqlCommand(sql, connection, transaction);
        AddParameters(command, values);
        return command;
    }

    private static void AddParameters(NpgsqlCommand command, params object[] values)
    {
        foreach (var value in values)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = value });
        }
    }
}
