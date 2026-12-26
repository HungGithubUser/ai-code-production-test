using Npgsql;

namespace BookingService;

public static class BookingStatus
{
    /// <summary>A seat is held; the outcome of the payment is not known yet.</summary>
    public const string Pending = "pending";
    public const string Confirmed = "confirmed";
    public const string Declined = "declined";
    public const string SoldOut = "sold_out";
}

public sealed record EventDetails(Guid EventId, string Name, int Capacity, long PriceCents, long SeatsBooked);

/// <summary>One booking request, identified by its idempotency key, and its result.</summary>
public sealed record Booking(
    Guid Id, Guid EventId, string CustomerId, long AmountCents, string Status, Guid LeaseToken, int Attempts);

/// <summary>
/// All database access. Transactions that touch both tables lock the event row first,
/// so they cannot deadlock.
/// </summary>
public sealed class Store(NpgsqlDataSource dataSource)
{
    // While a lease is valid, only its holder talks to the payment provider about the booking.
    // It must outlast one payment attempt, which is at most two provider requests.
    private const string LeaseDuration = "interval '30 seconds'";

    private const string BookingColumns =
        "id, event_id, customer_id, amount_cents, status, lease_token, attempts";

    public async Task CreateSchemaAsync()
    {
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();

        // Both instances may start at the same time; CREATE ... IF NOT EXISTS alone is not race-free.
        await ExecuteAsync(connection, "SELECT pg_advisory_xact_lock(727001)");
        await ExecuteAsync(connection, """
            CREATE TABLE IF NOT EXISTS events (
                id          uuid PRIMARY KEY,
                name        text NOT NULL,
                capacity    integer NOT NULL CHECK (capacity >= 0),
                price_cents bigint NOT NULL CHECK (price_cents >= 0),
                -- Seats of confirmed and pending bookings together.
                seats_taken integer NOT NULL DEFAULT 0,
                CHECK (seats_taken BETWEEN 0 AND capacity)
            )
            """);
        await ExecuteAsync(connection, """
            CREATE TABLE IF NOT EXISTS bookings (
                id              uuid PRIMARY KEY,
                idempotency_key text NOT NULL UNIQUE,
                event_id        uuid NOT NULL REFERENCES events (id),
                customer_id     text NOT NULL,
                amount_cents    bigint NOT NULL,
                status          text NOT NULL
                                CHECK (status IN ('pending', 'confirmed', 'declined', 'sold_out')),
                charge_id       text,
                lease_token     uuid NOT NULL,
                leased_until    timestamptz NOT NULL,
                attempts        integer NOT NULL DEFAULT 1,
                created_at      timestamptz NOT NULL DEFAULT now(),
                CHECK (status <> 'confirmed' OR charge_id IS NOT NULL)
            )
            """);
        await ExecuteAsync(connection, """
            CREATE INDEX IF NOT EXISTS bookings_confirmed ON bookings (event_id) WHERE status = 'confirmed'
            """);
        await ExecuteAsync(connection, """
            CREATE INDEX IF NOT EXISTS bookings_pending ON bookings (leased_until) WHERE status = 'pending'
            """);

        await transaction.CommitAsync();
    }

    public async Task<Guid> CreateEventAsync(string name, int capacity, long priceCents)
    {
        var id = Guid.CreateVersion7();
        await using var connection = await dataSource.OpenConnectionAsync();
        await ExecuteAsync(connection,
            "INSERT INTO events (id, name, capacity, price_cents) VALUES ($1, $2, $3, $4)",
            id, name, capacity, priceCents);
        return id;
    }

    public async Task<EventDetails?> GetEventAsync(Guid id)
    {
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var command = CreateCommand(connection, """
            SELECT e.id, e.name, e.capacity, e.price_cents,
                   (SELECT count(*) FROM bookings b WHERE b.event_id = e.id AND b.status = 'confirmed')
            FROM events e
            WHERE e.id = $1
            """, id);
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync()
            ? new EventDetails(
                reader.GetGuid(0), reader.GetString(1), reader.GetInt32(2), reader.GetInt64(3), reader.GetInt64(4))
            : null;
    }

    public Task<Booking?> FindByKeyAsync(string idempotencyKey) =>
        QueryBookingAsync($"SELECT {BookingColumns} FROM bookings WHERE idempotency_key = $1", idempotencyKey);

    public Task<Booking?> GetBookingAsync(Guid id) =>
        QueryBookingAsync($"SELECT {BookingColumns} FROM bookings WHERE id = $1", id);

    /// <summary>
    /// Records the request: as pending with a seat held and leased to <paramref name="leaseToken"/>,
    /// or as sold out. If the key already exists, returns the existing booking.
    /// Returns null when the event does not exist.
    /// </summary>
    public async Task<Booking?> ReserveAsync(Guid eventId, string idempotencyKey, string customerId, Guid leaseToken)
    {
        await using (var connection = await dataSource.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            long priceCents;
            bool seatFree;
            await using (var command = CreateCommand(connection,
                "SELECT price_cents, seats_taken < capacity FROM events WHERE id = $1 FOR UPDATE", eventId))
            await using (var reader = await command.ExecuteReaderAsync())
            {
                if (!await reader.ReadAsync())
                {
                    return null;
                }
                priceCents = reader.GetInt64(0);
                seatFree = reader.GetBoolean(1);
            }

            var booking = new Booking(
                Guid.CreateVersion7(), eventId, customerId, priceCents,
                seatFree ? BookingStatus.Pending : BookingStatus.SoldOut, leaseToken, Attempts: 1);

            var inserted = await ExecuteAsync(connection, $"""
                INSERT INTO bookings
                    (id, idempotency_key, event_id, customer_id, amount_cents, status, lease_token, leased_until)
                VALUES ($1, $2, $3, $4, $5, $6, $7, clock_timestamp() + {LeaseDuration})
                ON CONFLICT (idempotency_key) DO NOTHING
                """,
                booking.Id, idempotencyKey, eventId, customerId, priceCents, booking.Status, leaseToken);

            if (inserted == 1)
            {
                if (seatFree)
                {
                    await ExecuteAsync(connection,
                        "UPDATE events SET seats_taken = seats_taken + 1 WHERE id = $1", eventId);
                }
                await transaction.CommitAsync();
                return booking;
            }
        }

        // A concurrent request with the same key was first.
        return await FindByKeyAsync(idempotencyKey);
    }

    /// <summary>Takes over a pending booking that nobody is working on; null if there is nothing to take.</summary>
    public Task<Booking?> TryLeaseAsync(Guid id, Guid leaseToken) =>
        QueryBookingAsync($"""
            UPDATE bookings
            SET lease_token = $2, leased_until = now() + {LeaseDuration}, attempts = attempts + 1
            WHERE id = $1 AND status = 'pending' AND leased_until <= now()
            RETURNING {BookingColumns}
            """, id, leaseToken);

    /// <summary>
    /// Leases the pending booking that was abandoned longest ago. The margin of a few seconds
    /// spaces out attempts while the payment provider is failing.
    /// </summary>
    public Task<Booking?> TryLeaseAbandonedAsync(Guid leaseToken) =>
        QueryBookingAsync($"""
            UPDATE bookings
            SET lease_token = $1, leased_until = now() + {LeaseDuration}, attempts = attempts + 1
            WHERE id = (
                SELECT id FROM bookings
                WHERE status = 'pending' AND leased_until < now() - interval '5 seconds'
                ORDER BY leased_until
                LIMIT 1
                FOR UPDATE SKIP LOCKED)
            RETURNING {BookingColumns}
            """, leaseToken);

    /// <summary>
    /// Confirms a paid booking. This is correct even if the lease was lost in the meantime:
    /// the customer has paid and a pending booking still holds its seat.
    /// </summary>
    public async Task ConfirmAsync(Booking booking, string chargeId)
    {
        await using var connection = await dataSource.OpenConnectionAsync();
        await ExecuteAsync(connection,
            "UPDATE bookings SET status = 'confirmed', charge_id = $2 WHERE id = $1 AND status = 'pending'",
            booking.Id, chargeId);
    }

    /// <summary>
    /// Marks the booking declined and frees its seat. Does nothing if the lease was lost,
    /// because the new holder may have succeeded in charging the customer.
    /// </summary>
    public async Task DeclineAsync(Booking booking)
    {
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();

        await ExecuteAsync(connection, "SELECT 1 FROM events WHERE id = $1 FOR UPDATE", booking.EventId);
        var updated = await ExecuteAsync(connection, """
            UPDATE bookings SET status = 'declined'
            WHERE id = $1 AND status = 'pending' AND lease_token = $2
            """, booking.Id, booking.LeaseToken);
        if (updated == 1)
        {
            await ExecuteAsync(connection,
                "UPDATE events SET seats_taken = seats_taken - 1 WHERE id = $1", booking.EventId);
        }

        await transaction.CommitAsync();
    }

    /// <summary>Lets the next attempt start right away. The booking stays pending and keeps its seat.</summary>
    public async Task ReleaseLeaseAsync(Booking booking)
    {
        await using var connection = await dataSource.OpenConnectionAsync();
        await ExecuteAsync(connection, """
            UPDATE bookings SET leased_until = now()
            WHERE id = $1 AND status = 'pending' AND lease_token = $2
            """, booking.Id, booking.LeaseToken);
    }

    private async Task<Booking?> QueryBookingAsync(string sql, params object[] parameters)
    {
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var command = CreateCommand(connection, sql, parameters);
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync()
            ? new Booking(
                reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetInt64(3),
                reader.GetString(4), reader.GetGuid(5), reader.GetInt32(6))
            : null;
    }

    private static async Task<int> ExecuteAsync(NpgsqlConnection connection, string sql, params object[] parameters)
    {
        await using var command = CreateCommand(connection, sql, parameters);
        return await command.ExecuteNonQueryAsync();
    }

    // Npgsql runs every command on a connection inside that connection's open transaction.
    private static NpgsqlCommand CreateCommand(NpgsqlConnection connection, string sql, params object[] parameters)
    {
        var command = new NpgsqlCommand(sql, connection);
        foreach (var value in parameters)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = value });
        }
        return command;
    }
}
