using Npgsql;

namespace BookingService;

public static class BookingStatus
{
    /// <summary>Holds a seat; the outcome of the payment is not yet recorded.</summary>
    public const string Pending = "pending";
    public const string Confirmed = "confirmed";
    public const string Declined = "declined";
    public const string SoldOut = "sold_out";
    public const string UnknownEvent = "unknown_event";
}

/// <summary>One row per Idempotency-Key: the booking, or the refusal that was answered for that key.</summary>
public sealed record Booking(
    Guid Id, Guid? EventId, string CustomerId, int AmountCents, string Status, int ChargeAttempt);

public sealed record EventView(string EventId, string Name, int Capacity, int PriceCents, long SeatsBooked);

public sealed class Store(NpgsqlDataSource db)
{
    // Longer than the worst case of one processing run (a few payment calls of at most 10 s each).
    private const string Lease = "interval '60 seconds'";

    private const string Columns = "id, event_id, customer_id, amount_cents, status, charge_attempt";

    public async Task CreateSchemaAsync(CancellationToken ct = default)
    {
        await using var connection = await db.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);

        // Both instances may start at the same time; the lock makes schema creation one at a time.
        await using var command = new NpgsqlCommand("""
            SELECT pg_advisory_xact_lock(727001);

            CREATE TABLE IF NOT EXISTS events (
                id          uuid PRIMARY KEY,
                name        text NOT NULL,
                capacity    integer NOT NULL CHECK (capacity >= 0),
                price_cents integer NOT NULL CHECK (price_cents > 0)
            );

            CREATE TABLE IF NOT EXISTS bookings (
                id              uuid PRIMARY KEY,
                idempotency_key text NOT NULL UNIQUE,
                event_id        uuid NULL REFERENCES events (id),
                customer_id     text NOT NULL,
                amount_cents    integer NOT NULL,
                status          text NOT NULL,
                charge_id       text NULL,
                charge_attempt  integer NOT NULL DEFAULT 1,
                lease_token     uuid NULL,
                lease_until     timestamptz NULL,
                retries         integer NOT NULL DEFAULT 0,
                next_retry_at   timestamptz NOT NULL DEFAULT now(),
                created_at      timestamptz NOT NULL DEFAULT now()
            );

            CREATE INDEX IF NOT EXISTS bookings_event ON bookings (event_id, status);
            CREATE INDEX IF NOT EXISTS bookings_pending ON bookings (next_retry_at) WHERE status = 'pending';
            """, connection, tx);
        await command.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
    }

    public async Task<Guid> CreateEventAsync(string name, int capacity, int priceCents)
    {
        var id = Guid.NewGuid();
        await ExecuteAsync(
            "INSERT INTO events (id, name, capacity, price_cents) VALUES (@id, @name, @capacity, @price)",
            ("id", id), ("name", name), ("capacity", capacity), ("price", priceCents));
        return id;
    }

    public async Task<EventView?> GetEventAsync(Guid id)
    {
        await using var command = db.CreateCommand("""
            SELECT name, capacity, price_cents,
                   (SELECT count(*) FROM bookings WHERE event_id = e.id AND status = 'confirmed')
            FROM events e WHERE id = @id
            """);
        command.Parameters.AddWithValue("id", id);
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync()
            ? new EventView(id.ToString(), reader.GetString(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetInt64(3))
            : null;
    }

    public Task<Booking?> FindByKeyAsync(string key) =>
        QueryBookingAsync($"SELECT {Columns} FROM bookings WHERE idempotency_key = @key", ("key", key));

    public Task<Booking?> FindByIdAsync(Guid id) =>
        QueryBookingAsync($"SELECT {Columns} FROM bookings WHERE id = @id", ("id", id));

    /// <summary>
    /// Records the first request for a key. If a seat is free it is held by a pending booking and the
    /// caller gets the lease on it. If another request recorded the key first, that row is returned.
    /// </summary>
    public async Task<(Booking Booking, Guid? LeaseToken)> ReserveAsync(string key, Guid? eventId, string customerId)
    {
        await using (var connection = await db.OpenConnectionAsync())
        await using (var tx = await connection.BeginTransactionAsync())
        {
            int? capacity = null;
            var price = 0;

            if (eventId is not null)
            {
                // The row lock serialises reservations for one event across both instances.
                await using var lockEvent = new NpgsqlCommand(
                    "SELECT capacity, price_cents FROM events WHERE id = @id FOR UPDATE", connection, tx);
                lockEvent.Parameters.AddWithValue("id", eventId.Value);
                await using var reader = await lockEvent.ExecuteReaderAsync();
                if (await reader.ReadAsync())
                {
                    capacity = reader.GetInt32(0);
                    price = reader.GetInt32(1);
                }
            }

            string status;
            if (capacity is null)
            {
                status = BookingStatus.UnknownEvent;
                eventId = null;
            }
            else
            {
                await using var count = new NpgsqlCommand(
                    "SELECT count(*) FROM bookings WHERE event_id = @id AND status IN ('pending', 'confirmed')",
                    connection, tx);
                count.Parameters.AddWithValue("id", eventId!.Value);
                var taken = (long)(await count.ExecuteScalarAsync())!;
                status = taken < capacity ? BookingStatus.Pending : BookingStatus.SoldOut;
            }

            var id = Guid.NewGuid();
            Guid? token = status == BookingStatus.Pending ? Guid.NewGuid() : null;

            await using var insert = new NpgsqlCommand($"""
                INSERT INTO bookings (id, idempotency_key, event_id, customer_id, amount_cents, status, lease_token, lease_until)
                VALUES (@id, @key, @event, @customer, @amount, @status, @token,
                        CASE WHEN @status = 'pending' THEN now() + {Lease} END)
                ON CONFLICT (idempotency_key) DO NOTHING
                """, connection, tx);
            insert.Parameters.AddWithValue("id", id);
            insert.Parameters.AddWithValue("key", key);
            insert.Parameters.AddWithValue("event", NpgsqlTypes.NpgsqlDbType.Uuid, (object?)eventId ?? DBNull.Value);
            insert.Parameters.AddWithValue("customer", customerId);
            insert.Parameters.AddWithValue("amount", price);
            insert.Parameters.AddWithValue("status", NpgsqlTypes.NpgsqlDbType.Text, status);
            insert.Parameters.AddWithValue("token", NpgsqlTypes.NpgsqlDbType.Uuid, (object?)token ?? DBNull.Value);

            if (await insert.ExecuteNonQueryAsync() == 1)
            {
                await tx.CommitAsync();
                return (new Booking(id, eventId, customerId, price, status, 1), token);
            }
        }

        return ((await FindByKeyAsync(key))!, null);
    }

    /// <summary>Gives the caller the exclusive right to process a pending booking for a limited time.</summary>
    public async Task<Guid?> TryClaimAsync(Guid id)
    {
        var token = Guid.NewGuid();
        var rows = await ExecuteAsync($"""
            UPDATE bookings SET lease_token = @token, lease_until = now() + {Lease}
            WHERE id = @id AND status = 'pending' AND (lease_until IS NULL OR lease_until < now())
            """, ("id", id), ("token", token));
        return rows == 1 ? token : null;
    }

    /// <summary>Ends a lease. A booking that is still pending is retried later, with increasing delay.</summary>
    public Task ReleaseAsync(Guid id, Guid token) => ExecuteAsync("""
        UPDATE bookings SET lease_token = NULL, lease_until = NULL, retries = retries + 1,
               next_retry_at = now() + make_interval(secs => least(300, power(2, least(retries, 9))))
        WHERE id = @id AND lease_token = @token
        """, ("id", id), ("token", token));

    // A successful charge is a fact about the booking, so it is recorded even if the lease has expired.
    public Task ConfirmAsync(Guid id, string chargeId) => ExecuteAsync(
        "UPDATE bookings SET status = 'confirmed', charge_id = @charge WHERE id = @id AND status = 'pending'",
        ("id", id), ("charge", chargeId));

    // Freeing the seat is only allowed for the current lease holder.
    public Task DeclineAsync(Guid id, Guid token) => ExecuteAsync(
        "UPDATE bookings SET status = 'declined' WHERE id = @id AND status = 'pending' AND lease_token = @token",
        ("id", id), ("token", token));

    public Task NextChargeAttemptAsync(Guid id, Guid token, int current) => ExecuteAsync("""
        UPDATE bookings SET charge_attempt = charge_attempt + 1
        WHERE id = @id AND status = 'pending' AND lease_token = @token AND charge_attempt = @current
        """, ("id", id), ("token", token), ("current", current));

    public async Task<List<Guid>> FindDueAsync(int limit, CancellationToken ct)
    {
        await using var command = db.CreateCommand("""
            SELECT id FROM bookings
            WHERE status = 'pending' AND next_retry_at <= now() AND (lease_until IS NULL OR lease_until < now())
            ORDER BY next_retry_at LIMIT @limit
            """);
        command.Parameters.AddWithValue("limit", limit);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var ids = new List<Guid>();
        while (await reader.ReadAsync(ct))
            ids.Add(reader.GetGuid(0));
        return ids;
    }

    private async Task<int> ExecuteAsync(string sql, params (string Name, object Value)[] parameters)
    {
        await using var command = db.CreateCommand(sql);
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value);
        return await command.ExecuteNonQueryAsync();
    }

    private async Task<Booking?> QueryBookingAsync(string sql, (string Name, object Value) parameter)
    {
        await using var command = db.CreateCommand(sql);
        command.Parameters.AddWithValue(parameter.Name, parameter.Value);
        await using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync())
            return null;

        return new Booking(
            reader.GetGuid(0),
            reader.IsDBNull(1) ? null : reader.GetGuid(1),
            reader.GetString(2),
            reader.GetInt32(3),
            reader.GetString(4),
            reader.GetInt32(5));
    }
}
