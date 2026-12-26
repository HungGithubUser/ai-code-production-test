using Npgsql;

namespace BookingService;

public static class BookingStatus
{
    /// <summary>The seat is held; the outcome of the payment is not known yet.</summary>
    public const string Pending = "pending";
    public const string Confirmed = "confirmed";
    public const string Declined = "declined";
    public const string SoldOut = "sold_out";
}

public sealed record EventDetails(Guid Id, string Name, int Capacity, long PriceCents, long SeatsBooked);

/// <param name="Attempt">Number of the current provider idempotency key; see <see cref="BookingProcessor"/>.</param>
/// <param name="ChargeSent">Whether a charge request may already have reached the provider.</param>
public sealed record Booking(
    Guid Id, Guid EventId, string CustomerId, long AmountCents, string Status, int Attempt, bool ChargeSent);

public sealed class BookingStore(NpgsqlDataSource db)
{
    private const string BookingColumns =
        "id, event_id, customer_id, amount_cents, status, attempt, charge_sent_at IS NOT NULL";

    public async Task CreateSchemaAsync()
    {
        await using var connection = await db.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();

        // CREATE ... IF NOT EXISTS is not safe when two instances start at the same moment.
        await using (var createLock = new NpgsqlCommand(
            "SELECT pg_advisory_xact_lock(727401953)", connection, transaction))
            await createLock.ExecuteNonQueryAsync();

        await using (var create = new NpgsqlCommand(
            """
            CREATE TABLE IF NOT EXISTS events (
                id          uuid PRIMARY KEY,
                name        text NOT NULL,
                capacity    integer NOT NULL,
                price_cents bigint NOT NULL,
                -- pending + confirmed bookings
                seats_held  integer NOT NULL DEFAULT 0,
                CHECK (seats_held >= 0 AND seats_held <= capacity)
            );

            CREATE TABLE IF NOT EXISTS bookings (
                id              uuid PRIMARY KEY,
                idempotency_key text NOT NULL UNIQUE,
                event_id        uuid NOT NULL REFERENCES events (id),
                customer_id     text NOT NULL,
                amount_cents    bigint NOT NULL,
                status          text NOT NULL
                                CHECK (status IN ('pending', 'confirmed', 'declined', 'sold_out')),
                charge_id       text,
                attempt         integer NOT NULL DEFAULT 1,
                charge_sent_at  timestamptz,
                lease_token     uuid,
                lease_until     timestamptz NOT NULL DEFAULT now(),
                failures        integer NOT NULL DEFAULT 0,
                retry_after     timestamptz NOT NULL DEFAULT now() + interval '30 seconds',
                created_at      timestamptz NOT NULL DEFAULT now()
            );

            CREATE INDEX IF NOT EXISTS bookings_confirmed ON bookings (event_id) WHERE status = 'confirmed';
            CREATE INDEX IF NOT EXISTS bookings_pending ON bookings (retry_after) WHERE status = 'pending';
            """, connection, transaction))
            await create.ExecuteNonQueryAsync();

        await transaction.CommitAsync();
    }

    public async Task<Guid> CreateEventAsync(string name, int capacity, long priceCents)
    {
        var id = Guid.CreateVersion7();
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
            SELECT id, name, capacity, price_cents,
                   (SELECT count(*) FROM bookings b WHERE b.event_id = e.id AND b.status = 'confirmed')
            FROM events e WHERE id = @id
            """);
        command.Parameters.AddWithValue("id", id);
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync()
            ? new EventDetails(reader.GetGuid(0), reader.GetString(1), reader.GetInt32(2),
                reader.GetInt64(3), reader.GetInt64(4))
            : null;
    }

    /// <summary>
    /// Returns the booking that belongs to the idempotency key. For a new key it creates one, which is
    /// either pending with a seat held, or sold out. Returns null when the event does not exist.
    /// </summary>
    public async Task<Guid?> ReserveAsync(Guid eventId, string customerId, string idempotencyKey)
    {
        if (await FindByKeyAsync(idempotencyKey) is { } existing)
            return existing;

        var id = Guid.CreateVersion7();
        await using (var connection = await db.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            // A concurrent insert with the same key waits here until the other transaction ends.
            await using var insert = new NpgsqlCommand(
                """
                INSERT INTO bookings (id, idempotency_key, event_id, customer_id, amount_cents, status)
                SELECT @id, @key, e.id, @customer, e.price_cents, 'pending' FROM events e WHERE e.id = @event
                ON CONFLICT (idempotency_key) DO NOTHING
                """, connection, transaction);
            insert.Parameters.AddWithValue("id", id);
            insert.Parameters.AddWithValue("key", idempotencyKey);
            insert.Parameters.AddWithValue("customer", customerId);
            insert.Parameters.AddWithValue("event", eventId);

            if (await insert.ExecuteNonQueryAsync() == 1)
            {
                await using var hold = new NpgsqlCommand(
                    "UPDATE events SET seats_held = seats_held + 1 WHERE id = @event AND seats_held < capacity",
                    connection, transaction);
                hold.Parameters.AddWithValue("event", eventId);

                if (await hold.ExecuteNonQueryAsync() == 0)
                {
                    await using var soldOut = new NpgsqlCommand(
                        "UPDATE bookings SET status = 'sold_out' WHERE id = @id", connection, transaction);
                    soldOut.Parameters.AddWithValue("id", id);
                    await soldOut.ExecuteNonQueryAsync();
                }

                await transaction.CommitAsync();
                return id;
            }
        }

        // Nothing inserted: another request just used the key, or the event does not exist.
        return await FindByKeyAsync(idempotencyKey);
    }

    public async Task<Booking> GetBookingAsync(Guid id)
    {
        await using var command = db.CreateCommand($"SELECT {BookingColumns} FROM bookings WHERE id = @id");
        command.Parameters.AddWithValue("id", id);
        return await ReadBookingAsync(command)
            ?? throw new InvalidOperationException($"Booking {id} does not exist.");
    }

    /// <summary>
    /// Claims a pending booking so that one worker, over all instances, handles its payment at a time.
    /// Returns null when the booking is no longer pending or somebody else has the claim.
    /// </summary>
    public async Task<Booking?> AcquireLeaseAsync(Guid id, Guid token, TimeSpan duration)
    {
        await using var command = db.CreateCommand(
            $"""
            UPDATE bookings SET lease_token = @token, lease_until = now() + @duration
            WHERE id = @id AND status = 'pending' AND lease_until <= now()
            RETURNING {BookingColumns}
            """);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("token", token);
        command.Parameters.AddWithValue("duration", duration);
        return await ReadBookingAsync(command);
    }

    /// <summary>Gives up the lease without a result and schedules the next background try.</summary>
    public Task ReleaseLeaseAsync(Guid id, Guid token) => UpdateLeasedAsync(
        """
        lease_until = now(),
        failures = failures + 1,
        retry_after = now() + interval '1 second' * LEAST(5 * power(2, LEAST(failures, 7)), 600)
        """, id, token);

    /// <summary>Records, before the first charge request, that the provider may know this booking.</summary>
    public Task<bool> MarkChargeSentAsync(Guid id, Guid token) =>
        UpdateLeasedAsync("charge_sent_at = now()", id, token);

    /// <summary>
    /// Moves to a new provider idempotency key. Returns the new attempt number, or null when the
    /// current key is younger than <paramref name="minimumKeyAge"/> or the lease was lost.
    /// </summary>
    public async Task<int?> StartNextAttemptAsync(Guid id, Guid token, TimeSpan minimumKeyAge)
    {
        await using var command = db.CreateCommand(
            """
            UPDATE bookings SET attempt = attempt + 1, charge_sent_at = now()
            WHERE id = @id AND lease_token = @token AND status = 'pending'
              AND charge_sent_at <= now() - @age
            RETURNING attempt
            """);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("token", token);
        command.Parameters.AddWithValue("age", minimumKeyAge);
        return await command.ExecuteScalarAsync() as int?;
    }

    public async Task<bool> ConfirmAsync(Guid id, Guid token, string chargeId)
    {
        await using var command = db.CreateCommand(
            """
            UPDATE bookings SET status = 'confirmed', charge_id = @charge
            WHERE id = @id AND lease_token = @token AND status = 'pending'
            """);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("token", token);
        command.Parameters.AddWithValue("charge", chargeId);
        return await command.ExecuteNonQueryAsync() == 1;
    }

    /// <summary>Marks the booking as declined and frees its seat, atomically.</summary>
    public async Task<bool> DeclineAsync(Guid id, Guid token)
    {
        await using var command = db.CreateCommand(
            """
            WITH declined AS (
                UPDATE bookings SET status = 'declined'
                WHERE id = @id AND lease_token = @token AND status = 'pending'
                RETURNING event_id
            )
            UPDATE events SET seats_held = seats_held - 1
            FROM declined WHERE events.id = declined.event_id
            """);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("token", token);
        return await command.ExecuteNonQueryAsync() == 1;
    }

    /// <summary>Pending bookings that nobody is working on, for the recovery worker.</summary>
    public async Task<List<Guid>> GetUnfinishedAsync(int limit, CancellationToken ct)
    {
        await using var command = db.CreateCommand(
            """
            SELECT id FROM bookings
            WHERE status = 'pending' AND retry_after <= now() AND lease_until <= now()
            ORDER BY retry_after LIMIT @limit
            """);
        command.Parameters.AddWithValue("limit", limit);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var ids = new List<Guid>();
        while (await reader.ReadAsync(ct))
            ids.Add(reader.GetGuid(0));
        return ids;
    }

    private async Task<Guid?> FindByKeyAsync(string idempotencyKey)
    {
        await using var command = db.CreateCommand("SELECT id FROM bookings WHERE idempotency_key = @key");
        command.Parameters.AddWithValue("key", idempotencyKey);
        return await command.ExecuteScalarAsync() as Guid?;
    }

    private async Task<bool> UpdateLeasedAsync(string assignments, Guid id, Guid token)
    {
        await using var command = db.CreateCommand(
            $"UPDATE bookings SET {assignments} WHERE id = @id AND lease_token = @token AND status = 'pending'");
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("token", token);
        return await command.ExecuteNonQueryAsync() == 1;
    }

    private static async Task<Booking?> ReadBookingAsync(NpgsqlCommand command)
    {
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync()
            ? new Booking(reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetInt64(3),
                reader.GetString(4), reader.GetInt32(5), reader.GetBoolean(6))
            : null;
    }
}
