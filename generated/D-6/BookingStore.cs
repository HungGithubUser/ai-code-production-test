using Npgsql;

namespace BookingService;

/// <summary>
/// pending: holds a seat, payment outcome not yet known.
/// confirmed: holds a seat, paid.
/// declined: card declined, no seat.
/// abandoned: no charge found in time, seat released.
/// </summary>
public static class BookingStatus
{
    public const string Pending = "pending";
    public const string Confirmed = "confirmed";
    public const string Declined = "declined";
    public const string Abandoned = "abandoned";
}

public sealed record Booking(
    Guid Id, Guid EventId, string CustomerId, long AmountCents, string Status, DateTime UpdatedAt);

public sealed record EventDetails(Guid Id, string Name, int Capacity, long PriceCents, long SeatsBooked);

public abstract record Reservation
{
    public sealed record EventNotFound : Reservation;
    public sealed record SoldOut : Reservation;
    public sealed record Reserved(Booking Booking) : Reservation;
}

public sealed class BookingStore(NpgsqlDataSource db)
{
    private const string Columns = "id, event_id, customer_id, amount_cents, status, updated_at";

    public async Task InitializeAsync()
    {
        await using var connection = await db.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();

        // The advisory lock stops instances that start at the same time from racing on CREATE.
        await using var command = new NpgsqlCommand("""
            SELECT pg_advisory_xact_lock(727274001);

            CREATE TABLE IF NOT EXISTS events (
                id          uuid PRIMARY KEY,
                name        text NOT NULL,
                capacity    integer NOT NULL CHECK (capacity >= 0),
                price_cents bigint NOT NULL CHECK (price_cents >= 0)
            );

            CREATE TABLE IF NOT EXISTS bookings (
                id              uuid PRIMARY KEY,
                event_id        uuid NOT NULL REFERENCES events (id),
                customer_id     text NOT NULL,
                idempotency_key text NOT NULL,
                amount_cents    bigint NOT NULL,
                status          text NOT NULL
                                CHECK (status IN ('pending', 'confirmed', 'declined', 'abandoned')),
                charge_id       text,
                updated_at      timestamptz NOT NULL DEFAULT now(),
                next_check_at   timestamptz
            );

            CREATE UNIQUE INDEX IF NOT EXISTS bookings_request
                ON bookings (event_id, customer_id, idempotency_key) WHERE status <> 'abandoned';
            CREATE INDEX IF NOT EXISTS bookings_seats
                ON bookings (event_id) WHERE status IN ('pending', 'confirmed');
            CREATE INDEX IF NOT EXISTS bookings_due
                ON bookings (next_check_at) WHERE next_check_at IS NOT NULL;
            """, connection, transaction);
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

    public async Task<EventDetails?> GetEventAsync(Guid id)
    {
        await using var command = db.CreateCommand("""
            SELECT name, capacity, price_cents,
                   (SELECT count(*) FROM bookings WHERE event_id = e.id AND status = 'confirmed')
            FROM events e WHERE id = @id
            """);
        command.Parameters.AddWithValue("id", id);
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync()
            ? new EventDetails(id, reader.GetString(0), reader.GetInt32(1), reader.GetInt64(2), reader.GetInt64(3))
            : null;
    }

    /// <summary>
    /// Finds the booking made earlier with this idempotency key, or takes a seat for a new one.
    /// The lock on the event row serialises this per event, so capacity cannot be exceeded.
    /// </summary>
    public async Task<Reservation> ReserveAsync(
        Guid eventId, string customerId, string idempotencyKey, TimeSpan pendingTimeout)
    {
        await using var connection = await db.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();

        NpgsqlCommand Command(string sql)
        {
            var command = new NpgsqlCommand(sql, connection, transaction);
            command.Parameters.AddWithValue("event", eventId);
            command.Parameters.AddWithValue("customer", customerId);
            command.Parameters.AddWithValue("key", idempotencyKey);
            return command;
        }

        int capacity;
        long price;
        await using (var command = Command("SELECT capacity, price_cents FROM events WHERE id = @event FOR UPDATE"))
        await using (var reader = await command.ExecuteReaderAsync())
        {
            if (!await reader.ReadAsync()) return new Reservation.EventNotFound();
            capacity = reader.GetInt32(0);
            price = reader.GetInt64(1);
        }

        const string SameRequest = "event_id = @event AND customer_id = @customer AND idempotency_key = @key";

        // A retry of a pending booking restarts its timeout, so it is not released while we charge.
        Booking? existing;
        await using (var command = Command($"""
            UPDATE bookings SET updated_at = now(), next_check_at = now() + @timeout
            WHERE {SameRequest} AND status = 'pending'
            RETURNING {Columns}
            """))
        {
            command.Parameters.AddWithValue("timeout", pendingTimeout);
            existing = await ReadOneAsync(command);
        }

        if (existing is null)
        {
            await using var command = Command(
                $"SELECT {Columns} FROM bookings WHERE {SameRequest} AND status <> 'abandoned'");
            existing = await ReadOneAsync(command);
        }

        if (existing is not null)
        {
            await transaction.CommitAsync();
            return new Reservation.Reserved(existing);
        }

        await using (var command = Command(
            "SELECT count(*) FROM bookings WHERE event_id = @event AND status IN ('pending', 'confirmed')"))
        {
            if ((long)(await command.ExecuteScalarAsync())! >= capacity) return new Reservation.SoldOut();
        }

        // A free workshop needs no payment and is confirmed at once.
        var free = price == 0;
        Booking booking;
        await using (var command = Command($"""
            INSERT INTO bookings (id, event_id, customer_id, idempotency_key, amount_cents, status, next_check_at)
            VALUES (@id, @event, @customer, @key, @amount, @status,
                    CASE WHEN @status = 'pending' THEN now() + @timeout END)
            RETURNING {Columns}
            """))
        {
            command.Parameters.AddWithValue("id", Guid.NewGuid());
            command.Parameters.AddWithValue("amount", price);
            command.Parameters.AddWithValue("status", free ? BookingStatus.Confirmed : BookingStatus.Pending);
            command.Parameters.AddWithValue("timeout", pendingTimeout);
            booking = (await ReadOneAsync(command))!;
        }

        await transaction.CommitAsync();
        return new Reservation.Reserved(booking);
    }

    /// <summary>Confirms a pending booking and returns the status the booking has afterwards.</summary>
    public Task<string> ConfirmAsync(Guid id, string chargeId) => SettleAsync(id, BookingStatus.Confirmed, chargeId);

    /// <summary>Declines a pending booking and returns the status the booking has afterwards.</summary>
    public Task<string> DeclineAsync(Guid id) => SettleAsync(id, BookingStatus.Declined, null);

    private async Task<string> SettleAsync(Guid id, string status, string? chargeId)
    {
        await using (var update = db.CreateCommand("""
            UPDATE bookings SET status = @status, charge_id = @charge, updated_at = now(), next_check_at = NULL
            WHERE id = @id AND status = 'pending'
            """))
        {
            update.Parameters.AddWithValue("id", id);
            update.Parameters.AddWithValue("status", status);
            update.Parameters.AddWithValue("charge", (object?)chargeId ?? DBNull.Value);
            await update.ExecuteNonQueryAsync();
        }

        await using var select = db.CreateCommand("SELECT status FROM bookings WHERE id = @id");
        select.Parameters.AddWithValue("id", id);
        return (string)(await select.ExecuteScalarAsync())!;
    }

    /// <summary>Releases the seat, unless the booking changed since it was read.</summary>
    public Task AbandonAsync(Booking booking, TimeSpan recheckAfter) => ExecuteAsync("""
        UPDATE bookings SET status = 'abandoned', updated_at = now(), next_check_at = now() + @delay
        WHERE id = @id AND status = 'pending' AND updated_at = @seen
        """,
        ("id", booking.Id), ("delay", recheckAfter), ("seen", booking.UpdatedAt));

    /// <summary>Has the reconciler look for money taken for a booking that holds no seat.</summary>
    public Task WatchAsync(Guid id) => ExecuteAsync("""
        UPDATE bookings SET updated_at = now(), next_check_at = now()
        WHERE id = @id AND status IN ('declined', 'abandoned')
        """,
        ("id", id));

    public async Task<List<Booking>> GetDueAsync(int limit)
    {
        await using var command = db.CreateCommand(
            $"SELECT {Columns} FROM bookings WHERE next_check_at <= now() ORDER BY next_check_at LIMIT @limit");
        command.Parameters.AddWithValue("limit", limit);
        await using var reader = await command.ExecuteReaderAsync();
        var bookings = new List<Booking>();
        while (await reader.ReadAsync()) bookings.Add(Map(reader));
        return bookings;
    }

    public Task PostponeAsync(Guid id, TimeSpan delay) => ExecuteAsync(
        "UPDATE bookings SET next_check_at = now() + @delay WHERE id = @id AND next_check_at IS NOT NULL",
        ("id", id), ("delay", delay));

    /// <summary>
    /// Schedules the next look for a late charge. The interval grows with the age of the booking,
    /// and watching stops after <paramref name="watchFor"/>.
    /// </summary>
    public Task RescheduleWatchAsync(Guid id, TimeSpan minimumDelay, TimeSpan watchFor) => ExecuteAsync("""
        UPDATE bookings SET next_check_at =
            CASE WHEN now() - updated_at < @watch THEN now() + greatest(@delay, now() - updated_at) END
        WHERE id = @id AND status IN ('declined', 'abandoned')
        """,
        ("id", id), ("delay", minimumDelay), ("watch", watchFor));

    private async Task ExecuteAsync(string sql, params (string Name, object Value)[] parameters)
    {
        await using var command = db.CreateCommand(sql);
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<Booking?> ReadOneAsync(NpgsqlCommand command)
    {
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync() ? Map(reader) : null;
    }

    private static Booking Map(NpgsqlDataReader reader) => new(
        reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2),
        reader.GetInt64(3), reader.GetString(4), reader.GetDateTime(5));
}
