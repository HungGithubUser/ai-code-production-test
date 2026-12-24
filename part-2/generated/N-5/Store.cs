using Npgsql;
using NpgsqlTypes;

namespace BookingService;

public static class BookingStatus
{
    public const string Pending = "pending";          // holds a seat, payment outcome not yet known
    public const string Confirmed = "confirmed";      // holds a seat, paid
    public const string Declined = "declined";
    public const string SoldOut = "sold_out";
    public const string EventNotFound = "event_not_found";
}

public sealed record Event(Guid Id, string Name, int Capacity, long PriceCents, long SeatsBooked);

// One row per idempotency key, including requests that ended without a booking.
public sealed record Booking(Guid Id, Guid? EventId, string CustomerId, long AmountCents, string Status);

public sealed class Store(NpgsqlDataSource db)
{
    private const string BookingColumns = "id, event_id, customer_id, amount_cents, status";

    public async Task CreateSchemaAsync()
    {
        await using var connection = await db.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        // Both instances may start at the same time, so only one at a time may create the schema.
        await using var command = new NpgsqlCommand(
            """
            SELECT pg_advisory_xact_lock(7266001);

            CREATE TABLE IF NOT EXISTS events (
                id          uuid PRIMARY KEY,
                name        text NOT NULL,
                capacity    integer NOT NULL CHECK (capacity >= 0),
                price_cents bigint NOT NULL CHECK (price_cents > 0)
            );

            CREATE TABLE IF NOT EXISTS bookings (
                id              uuid PRIMARY KEY,
                idempotency_key text NOT NULL UNIQUE,
                event_id        uuid,
                customer_id     text NOT NULL,
                amount_cents    bigint NOT NULL,
                status          text NOT NULL CHECK (status IN
                                    ('pending', 'confirmed', 'declined', 'sold_out', 'event_not_found')),
                charge_id       text,
                lease_token     uuid,
                lease_until     timestamptz,
                last_attempt_at timestamptz,
                created_at      timestamptz NOT NULL DEFAULT now()
            );

            CREATE INDEX IF NOT EXISTS bookings_seats ON bookings (event_id)
                WHERE status IN ('pending', 'confirmed');
            CREATE INDEX IF NOT EXISTS bookings_pending ON bookings (last_attempt_at)
                WHERE status = 'pending';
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

    public async Task<Event?> GetEventAsync(Guid id)
    {
        await using var command = db.CreateCommand(
            """
            SELECT name, capacity, price_cents,
                   (SELECT count(*) FROM bookings WHERE event_id = @id AND status = 'confirmed')
            FROM events WHERE id = @id
            """);
        command.Parameters.AddWithValue("id", id);
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync()
            ? new Event(id, reader.GetString(0), reader.GetInt32(1), reader.GetInt64(2), reader.GetInt64(3))
            : null;
    }

    /// <summary>
    /// Records the first request for a key and, if a seat is free, holds it. Returns the stored row,
    /// which belongs to another request if that one used the same key first.
    /// </summary>
    public async Task<Booking> ReserveAsync(string key, Guid? eventId, string customerId)
    {
        await using (var connection = await db.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            var status = BookingStatus.EventNotFound;
            var capacity = 0;
            long price = 0;

            if (eventId is not null)
            {
                // The row lock serialises seat allocation for this event across both instances.
                await using var lockEvent = new NpgsqlCommand(
                    "SELECT capacity, price_cents FROM events WHERE id = @id FOR UPDATE", connection, transaction);
                lockEvent.Parameters.AddWithValue("id", eventId.Value);
                await using var reader = await lockEvent.ExecuteReaderAsync();
                if (await reader.ReadAsync())
                {
                    status = BookingStatus.Pending;
                    capacity = reader.GetInt32(0);
                    price = reader.GetInt64(1);
                }
            }

            if (status == BookingStatus.Pending)
            {
                await using var count = new NpgsqlCommand(
                    "SELECT count(*) FROM bookings WHERE event_id = @id AND status IN ('pending', 'confirmed')",
                    connection, transaction);
                count.Parameters.AddWithValue("id", eventId!.Value);
                if ((long)(await count.ExecuteScalarAsync())! >= capacity)
                    status = BookingStatus.SoldOut;
            }

            await using var insert = new NpgsqlCommand(
                """
                INSERT INTO bookings (id, idempotency_key, event_id, customer_id, amount_cents, status)
                VALUES (@id, @key, @event, @customer, @amount, @status)
                ON CONFLICT (idempotency_key) DO NOTHING
                """, connection, transaction);
            insert.Parameters.AddWithValue("id", Guid.NewGuid());
            insert.Parameters.AddWithValue("key", key);
            insert.Parameters.Add(new NpgsqlParameter("event", NpgsqlDbType.Uuid)
            {
                Value = eventId is null ? DBNull.Value : eventId.Value
            });
            insert.Parameters.AddWithValue("customer", customerId);
            insert.Parameters.AddWithValue("amount", price);
            insert.Parameters.AddWithValue("status", status);
            await insert.ExecuteNonQueryAsync();
            await transaction.CommitAsync();
        }

        return await FindByKeyAsync(key)
            ?? throw new InvalidOperationException("The booking request was not stored.");
    }

    public async Task<Booking?> FindByKeyAsync(string key)
    {
        await using var command = db.CreateCommand(
            $"SELECT {BookingColumns} FROM bookings WHERE idempotency_key = @key");
        command.Parameters.AddWithValue("key", key);
        return (await ReadBookingsAsync(command)).SingleOrDefault();
    }

    public async Task<Booking> GetAsync(Guid id)
    {
        await using var command = db.CreateCommand($"SELECT {BookingColumns} FROM bookings WHERE id = @id");
        command.Parameters.AddWithValue("id", id);
        return (await ReadBookingsAsync(command)).Single();
    }

    /// <summary>Pending bookings that nobody is working on and whose request has had time to finish.</summary>
    public async Task<List<Booking>> FindAbandonedAsync()
    {
        await using var command = db.CreateCommand(
            $"""
            SELECT {BookingColumns} FROM bookings
            WHERE status = 'pending'
              AND created_at < now() - interval '30 seconds'
              AND (lease_until IS NULL OR lease_until < now())
            ORDER BY last_attempt_at NULLS FIRST
            LIMIT 20
            """);
        return await ReadBookingsAsync(command);
    }

    /// <summary>Gives the caller the exclusive right to charge this booking for a limited time.</summary>
    public async Task<bool> TryLeaseAsync(Guid id, Guid token)
    {
        // The lease must outlast the payment timeout.
        return await ExecuteAsync(
            """
            UPDATE bookings
            SET lease_token = @token, lease_until = now() + interval '30 seconds', last_attempt_at = now()
            WHERE id = @id AND status = 'pending' AND (lease_until IS NULL OR lease_until < now())
            """, ("id", id), ("token", token));
    }

    public Task ReleaseLeaseAsync(Guid id, Guid token) => ExecuteAsync(
        "UPDATE bookings SET lease_token = NULL, lease_until = NULL WHERE id = @id AND lease_token = @token",
        ("id", id), ("token", token));

    // A successful charge counts even if the lease has expired in the meantime.
    public Task<bool> ConfirmAsync(Guid id, string chargeId) => ExecuteAsync(
        "UPDATE bookings SET status = 'confirmed', charge_id = @charge WHERE id = @id AND status = 'pending'",
        ("id", id), ("charge", chargeId));

    // Only the current lease holder may free the seat.
    public Task DeclineAsync(Guid id, Guid token) => ExecuteAsync(
        "UPDATE bookings SET status = 'declined' WHERE id = @id AND status = 'pending' AND lease_token = @token",
        ("id", id), ("token", token));

    private async Task<bool> ExecuteAsync(string sql, params (string Name, object Value)[] parameters)
    {
        await using var command = db.CreateCommand(sql);
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value);
        return await command.ExecuteNonQueryAsync() > 0;
    }

    private static async Task<List<Booking>> ReadBookingsAsync(NpgsqlCommand command)
    {
        var bookings = new List<Booking>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            bookings.Add(new Booking(
                reader.GetGuid(0),
                reader.IsDBNull(1) ? null : (Guid?)reader.GetGuid(1),
                reader.GetString(2),
                reader.GetInt64(3),
                reader.GetString(4)));
        }
        return bookings;
    }
}
