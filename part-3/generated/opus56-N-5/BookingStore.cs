using Npgsql;

namespace BookingService;

internal static class BookingStatus
{
    /// <summary>Holds a seat; the payment outcome is not known yet.</summary>
    public const string Pending = "pending";
    public const string Confirmed = "confirmed";
    public const string Declined = "declined";
    public const string SoldOut = "sold_out";
}

internal sealed record EventDetails(Guid Id, string Name, int Capacity, long PriceCents, long SeatsBooked);

/// <param name="Attempt">Number of the latest payment attempt; identifies who holds the lease.</param>
internal sealed record Booking(
    Guid Id, Guid EventId, string CustomerId, long AmountCents, string Status, int Attempt);

internal sealed class BookingStore(NpgsqlDataSource db)
{
    /// <summary>
    /// How long one payment attempt owns a pending booking. Must be well above
    /// <see cref="PaymentClient.Timeout"/>, so that attempts for one booking do not overlap.
    /// </summary>
    private const double LeaseSeconds = 20;

    private const string BookingColumns = "id, event_id, customer_id, amount_cents, status, attempt";

    public async Task CreateSchemaAsync()
    {
        await using var connection = await db.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();

        // Both instances may start at the same time; concurrent CREATE ... IF NOT EXISTS can fail.
        await using (var lockCommand = new NpgsqlCommand(
            "SELECT pg_advisory_xact_lock(727401982)", connection, transaction))
        {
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
                idempotency_key text NOT NULL UNIQUE,
                customer_id     text NOT NULL,
                amount_cents    bigint NOT NULL,
                status          text NOT NULL
                                CHECK (status IN ('pending', 'confirmed', 'declined', 'sold_out')),
                charge_id       text,
                attempt         integer NOT NULL DEFAULT 1,
                lease_until     timestamptz NOT NULL,
                next_attempt_at timestamptz NOT NULL DEFAULT now(),
                created_at      timestamptz NOT NULL DEFAULT now(),
                CHECK (status <> 'confirmed' OR charge_id IS NOT NULL)
            );

            CREATE INDEX IF NOT EXISTS bookings_seats_idx
                ON bookings (event_id, status) WHERE status IN ('pending', 'confirmed');

            CREATE INDEX IF NOT EXISTS bookings_pending_idx
                ON bookings (next_attempt_at) WHERE status = 'pending';
            """, connection, transaction))
        {
            await command.ExecuteNonQueryAsync();
        }

        await transaction.CommitAsync();
    }

    public async Task<Guid> CreateEventAsync(string name, int capacity, long priceCents, CancellationToken ct)
    {
        var id = Guid.NewGuid();
        await using var command = db.CreateCommand(
            "INSERT INTO events (id, name, capacity, price_cents) VALUES (@id, @name, @capacity, @price)");
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("name", name);
        command.Parameters.AddWithValue("capacity", capacity);
        command.Parameters.AddWithValue("price", priceCents);
        await command.ExecuteNonQueryAsync(ct);
        return id;
    }

    public async Task<EventDetails?> GetEventAsync(Guid id, CancellationToken ct)
    {
        await using var command = db.CreateCommand(
            """
            SELECT e.id, e.name, e.capacity, e.price_cents,
                   (SELECT count(*) FROM bookings b WHERE b.event_id = e.id AND b.status = 'confirmed')
            FROM events e
            WHERE e.id = @id
            """);
        command.Parameters.AddWithValue("id", id);
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct)
            ? new EventDetails(reader.GetGuid(0), reader.GetString(1), reader.GetInt32(2),
                reader.GetInt64(3), reader.GetInt64(4))
            : null;
    }

    public async Task<Booking?> FindByKeyAsync(string idempotencyKey, CancellationToken ct)
    {
        await using var command = db.CreateCommand(
            $"SELECT {BookingColumns} FROM bookings WHERE idempotency_key = @key");
        command.Parameters.AddWithValue("key", idempotencyKey);
        return await ReadBookingAsync(command, ct);
    }

    public async Task<Booking?> GetBookingAsync(Guid id, CancellationToken ct)
    {
        await using var command = db.CreateCommand($"SELECT {BookingColumns} FROM bookings WHERE id = @id");
        command.Parameters.AddWithValue("id", id);
        return await ReadBookingAsync(command, ct);
    }

    /// <summary>
    /// Records a request with a new key: as pending (seat held, lease owned by the caller) when a
    /// seat is free, otherwise as sold out. <c>Created</c> is false when the key turned out to be
    /// in use already; the existing booking is then returned. Null booking: unknown event.
    /// </summary>
    public async Task<(Booking? Booking, bool Created)> ReserveAsync(
        Guid eventId, string idempotencyKey, string customerId, CancellationToken ct)
    {
        await using (var connection = await db.OpenConnectionAsync(ct))
        await using (var transaction = await connection.BeginTransactionAsync(ct))
        {
            // The row lock serialises reservations per event across all instances.
            int capacity;
            long priceCents;
            await using (var lockEvent = new NpgsqlCommand(
                "SELECT capacity, price_cents FROM events WHERE id = @id FOR UPDATE", connection, transaction))
            {
                lockEvent.Parameters.AddWithValue("id", eventId);
                await using var reader = await lockEvent.ExecuteReaderAsync(ct);
                if (!await reader.ReadAsync(ct))
                    return (null, false);
                capacity = reader.GetInt32(0);
                priceCents = reader.GetInt64(1);
            }

            // A separate statement, so that its snapshot is taken after the lock was obtained.
            // Pending bookings count as taken: they may already have been paid.
            await using var insert = new NpgsqlCommand(
                $"""
                INSERT INTO bookings
                    (id, event_id, idempotency_key, customer_id, amount_cents, status, lease_until)
                SELECT @id, @event, @key, @customer, @amount,
                       CASE WHEN count(*) < @capacity THEN 'pending' ELSE 'sold_out' END,
                       clock_timestamp() + make_interval(secs => @lease)
                FROM bookings
                WHERE event_id = @event AND status IN ('pending', 'confirmed')
                ON CONFLICT (idempotency_key) DO NOTHING
                RETURNING {BookingColumns}
                """, connection, transaction);
            insert.Parameters.AddWithValue("id", Guid.NewGuid());
            insert.Parameters.AddWithValue("event", eventId);
            insert.Parameters.AddWithValue("key", idempotencyKey);
            insert.Parameters.AddWithValue("customer", customerId);
            insert.Parameters.AddWithValue("amount", priceCents);
            insert.Parameters.AddWithValue("capacity", capacity);
            insert.Parameters.AddWithValue("lease", LeaseSeconds);

            var created = await ReadBookingAsync(insert, ct);
            await transaction.CommitAsync(ct);
            if (created is not null)
                return (created, true);
        }

        return (await FindByKeyAsync(idempotencyKey, ct), false);
    }

    /// <summary>Takes over a pending booking that no other attempt is working on; null if not possible.</summary>
    public async Task<Booking?> TryClaimAsync(Guid id, CancellationToken ct)
    {
        await using var command = db.CreateCommand(
            $"""
            UPDATE bookings
            SET attempt = attempt + 1, lease_until = clock_timestamp() + make_interval(secs => @lease)
            WHERE id = @id AND status = 'pending' AND lease_until <= clock_timestamp()
            RETURNING {BookingColumns}
            """);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("lease", LeaseSeconds);
        return await ReadBookingAsync(command, ct);
    }

    /// <summary>Takes over any pending booking that is due for another attempt.</summary>
    public async Task<Booking?> TryClaimNextDueAsync(CancellationToken ct)
    {
        await using var command = db.CreateCommand(
            $"""
            UPDATE bookings
            SET attempt = attempt + 1, lease_until = clock_timestamp() + make_interval(secs => @lease)
            WHERE id = (
                SELECT id FROM bookings
                WHERE status = 'pending' AND lease_until <= now() AND next_attempt_at <= now()
                ORDER BY next_attempt_at
                LIMIT 1
                FOR UPDATE SKIP LOCKED)
            RETURNING {BookingColumns}
            """);
        command.Parameters.AddWithValue("lease", LeaseSeconds);
        return await ReadBookingAsync(command, ct);
    }

    /// <summary>A successful charge is final, whichever attempt learned about it.</summary>
    public async Task ConfirmAsync(Guid id, string chargeId)
    {
        await using var command = db.CreateCommand(
            "UPDATE bookings SET status = 'confirmed', charge_id = @charge WHERE id = @id AND status = 'pending'");
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("charge", chargeId);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>Frees the seat. Only the latest attempt may do this; a newer one may be charging now.</summary>
    public async Task DeclineAsync(Booking booking)
    {
        await using var command = db.CreateCommand(
            "UPDATE bookings SET status = 'declined' WHERE id = @id AND status = 'pending' AND attempt = @attempt");
        command.Parameters.AddWithValue("id", booking.Id);
        command.Parameters.AddWithValue("attempt", booking.Attempt);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>
    /// Gives up the lease after an attempt without a known outcome. A client retry can continue at
    /// once; the recovery worker waits longer after each attempt, up to a minute.
    /// </summary>
    public async Task ReleaseAsync(Booking booking)
    {
        await using var command = db.CreateCommand(
            """
            UPDATE bookings
            SET lease_until = now(),
                next_attempt_at = now() + make_interval(secs => least(60, power(2, least(attempt, 6))))
            WHERE id = @id AND status = 'pending' AND attempt = @attempt
            """);
        command.Parameters.AddWithValue("id", booking.Id);
        command.Parameters.AddWithValue("attempt", booking.Attempt);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<Booking?> ReadBookingAsync(NpgsqlCommand command, CancellationToken ct)
    {
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct)
            ? new Booking(reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2),
                reader.GetInt64(3), reader.GetString(4), reader.GetInt32(5))
            : null;
    }
}
