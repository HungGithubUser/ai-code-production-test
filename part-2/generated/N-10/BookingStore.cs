using Npgsql;
using NpgsqlTypes;

namespace BookingService;

public static class BookingStatus
{
    // Pending holds a seat while the outcome of the payment is not yet known.
    public const string Pending = "pending";

    // The other statuses are final: they are the answer to every request with the same key.
    public const string Confirmed = "confirmed";
    public const string Declined = "declined";
    public const string SoldOut = "sold_out";
    public const string EventNotFound = "event_not_found";
}

public sealed record Booking(Guid Id, Guid? EventId, string CustomerId, long AmountCents, string Status, int Attempt);

public sealed record EventDetails(Guid Id, string Name, int Capacity, long PriceCents, long SeatsBooked);

/// <summary>
/// All state lives in PostgreSQL, so that any number of instances can share it.
/// All lease times come from the database clock, so clock differences between instances do not matter.
/// </summary>
public sealed class BookingStore(NpgsqlDataSource db)
{
    private const string Columns = "id, event_id, customer_id, amount_cents, status, attempt";

    // Must be comfortably longer than the payment provider timeout.
    private const string Lease = "interval '30 seconds'";

    // How long an unowned pending booking is left to the client's own retry before the reconciler takes it.
    private const string RetryGrace = "interval '30 seconds'";

    public async Task CreateSchemaAsync()
    {
        await using var connection = await db.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();

        // The advisory lock stops two instances that start together from creating the tables at the same time.
        await using var command = new NpgsqlCommand(
            """
            SELECT pg_advisory_xact_lock(727274001);

            CREATE TABLE IF NOT EXISTS events (
                id          uuid PRIMARY KEY,
                name        text NOT NULL,
                capacity    integer NOT NULL CHECK (capacity >= 0),
                price_cents bigint NOT NULL CHECK (price_cents >= 0)
            );

            CREATE TABLE IF NOT EXISTS bookings (
                id              uuid PRIMARY KEY,
                idempotency_key text NOT NULL UNIQUE,
                event_id        uuid REFERENCES events (id),
                customer_id     text NOT NULL,
                amount_cents    bigint NOT NULL,
                status          text NOT NULL
                                CHECK (status IN ('pending', 'confirmed', 'declined', 'sold_out', 'event_not_found')),
                charge_id       text,
                attempt         integer NOT NULL DEFAULT 1,
                locked_until    timestamptz NOT NULL,
                created_at      timestamptz NOT NULL DEFAULT now()
            );

            CREATE INDEX IF NOT EXISTS bookings_event_status ON bookings (event_id, status);
            CREATE INDEX IF NOT EXISTS bookings_pending ON bookings (locked_until) WHERE status = 'pending';
            """,
            connection,
            transaction);
        await command.ExecuteNonQueryAsync();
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

    public async Task<EventDetails?> FindEventAsync(Guid id)
    {
        await using var command = db.CreateCommand(
            """
            SELECT name, capacity, price_cents,
                   (SELECT count(*) FROM bookings WHERE event_id = events.id AND status = 'confirmed')
            FROM events
            WHERE id = @id
            """);
        command.Parameters.AddWithValue("id", id);
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync()
            ? new EventDetails(id, reader.GetString(0), reader.GetInt32(1), reader.GetInt64(2), reader.GetInt64(3))
            : null;
    }

    public async Task<Booking?> FindByKeyAsync(string key)
    {
        await using var command = db.CreateCommand($"SELECT {Columns} FROM bookings WHERE idempotency_key = @key");
        command.Parameters.AddWithValue("key", key);
        return await ReadBookingAsync(command);
    }

    /// <summary>
    /// Records the first request for a key: a pending booking that holds a seat and is leased to the caller,
    /// or a final refusal. Returns null when nothing was recorded, because all free seats are held by
    /// payments that are still open, or because another request recorded the same key first.
    /// </summary>
    public async Task<Booking?> TryCreateAsync(string key, Guid? eventId, string customerId)
    {
        await using var connection = await db.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();

        int? capacity = null;
        long price = 0;
        if (eventId is not null)
        {
            // The row lock makes "count the taken seats, then take one" atomic per event, across instances.
            await using var lockEvent = new NpgsqlCommand(
                "SELECT capacity, price_cents FROM events WHERE id = @id FOR UPDATE", connection, transaction);
            lockEvent.Parameters.AddWithValue("id", eventId.Value);
            await using var reader = await lockEvent.ExecuteReaderAsync();
            if (await reader.ReadAsync())
            {
                capacity = reader.GetInt32(0);
                price = reader.GetInt64(1);
            }
        }

        string status;
        if (capacity is null)
        {
            status = BookingStatus.EventNotFound;
            eventId = null;
            price = 0;
        }
        else
        {
            await using var count = new NpgsqlCommand(
                """
                SELECT count(*) FILTER (WHERE status = 'confirmed'),
                       count(*) FILTER (WHERE status = 'pending')
                FROM bookings
                WHERE event_id = @id
                """,
                connection,
                transaction);
            count.Parameters.AddWithValue("id", eventId!.Value);
            await using var reader = await count.ExecuteReaderAsync();
            await reader.ReadAsync();
            var confirmed = reader.GetInt64(0);
            var pending = reader.GetInt64(1);

            if (confirmed >= capacity)
                status = BookingStatus.SoldOut;
            else if (confirmed + pending >= capacity)
                return null; // A held seat becomes free again if its payment is declined: not sold out yet.
            else
                status = BookingStatus.Pending;
        }

        await using var insert = new NpgsqlCommand(
            $"""
             INSERT INTO bookings (id, idempotency_key, event_id, customer_id, amount_cents, status, locked_until)
             VALUES (@id, @key, @event, @customer, @amount, @status, clock_timestamp() + {Lease})
             ON CONFLICT (idempotency_key) DO NOTHING
             RETURNING {Columns}
             """,
            connection,
            transaction);
        insert.Parameters.AddWithValue("id", Guid.NewGuid());
        insert.Parameters.AddWithValue("key", key);
        insert.Parameters.Add(new NpgsqlParameter("event", NpgsqlDbType.Uuid) { Value = (object?)eventId ?? DBNull.Value });
        insert.Parameters.AddWithValue("customer", customerId);
        insert.Parameters.AddWithValue("amount", price);
        insert.Parameters.AddWithValue("status", status);

        var booking = await ReadBookingAsync(insert);
        await transaction.CommitAsync();
        return booking;
    }

    /// <summary>Takes the lease on a pending booking that nobody else is working on.</summary>
    public async Task<Booking?> TryClaimAsync(Guid id)
    {
        await using var command = db.CreateCommand(
            $"""
             UPDATE bookings
             SET attempt = attempt + 1, locked_until = clock_timestamp() + {Lease}
             WHERE id = @id AND status = 'pending' AND locked_until <= clock_timestamp()
             RETURNING {Columns}
             """);
        command.Parameters.AddWithValue("id", id);
        return await ReadBookingAsync(command);
    }

    /// <summary>Takes the lease on one pending booking that has been left unfinished, if there is one.</summary>
    public async Task<Booking?> TryClaimAbandonedAsync()
    {
        await using var command = db.CreateCommand(
            $"""
             UPDATE bookings
             SET attempt = attempt + 1, locked_until = clock_timestamp() + {Lease}
             WHERE id = (
                 SELECT id FROM bookings
                 WHERE status = 'pending' AND locked_until < clock_timestamp() - {RetryGrace}
                 ORDER BY locked_until
                 LIMIT 1
                 FOR UPDATE SKIP LOCKED)
             RETURNING {Columns}
             """);
        return await ReadBookingAsync(command);
    }

    /// <summary>Gives up the lease after an unknown payment outcome. The booking stays pending.</summary>
    public async Task ReleaseAsync(Booking booking)
    {
        await using var command = db.CreateCommand(
            """
            UPDATE bookings SET locked_until = clock_timestamp()
            WHERE id = @id AND status = 'pending' AND attempt = @attempt
            """);
        command.Parameters.AddWithValue("id", booking.Id);
        command.Parameters.AddWithValue("attempt", booking.Attempt);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>Makes a pending booking final. Returns the booking as it is stored afterwards.</summary>
    public async Task<Booking> FinishAsync(Guid id, string status, string? chargeId)
    {
        await using (var update = db.CreateCommand(
            $"""
             UPDATE bookings SET status = @status, charge_id = @charge
             WHERE id = @id AND status = 'pending'
             RETURNING {Columns}
             """))
        {
            update.Parameters.AddWithValue("id", id);
            update.Parameters.AddWithValue("status", status);
            update.Parameters.Add(new NpgsqlParameter("charge", NpgsqlDbType.Text) { Value = (object?)chargeId ?? DBNull.Value });
            if (await ReadBookingAsync(update) is { } updated)
                return updated;
        }

        // Somebody else finished it first; their result stands.
        await using var select = db.CreateCommand($"SELECT {Columns} FROM bookings WHERE id = @id");
        select.Parameters.AddWithValue("id", id);
        return await ReadBookingAsync(select)
            ?? throw new InvalidOperationException($"Booking {id} does not exist.");
    }

    private static async Task<Booking?> ReadBookingAsync(NpgsqlCommand command)
    {
        await using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync())
            return null;

        return new Booking(
            reader.GetGuid(0),
            reader.IsDBNull(1) ? null : reader.GetGuid(1),
            reader.GetString(2),
            reader.GetInt64(3),
            reader.GetString(4),
            reader.GetInt32(5));
    }
}
