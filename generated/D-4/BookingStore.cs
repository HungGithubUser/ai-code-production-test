using Npgsql;

namespace BookingService;

/// <summary>
/// pending and confirmed bookings occupy a seat. declined and abandoned ones do not.
/// </summary>
public static class BookingStatus
{
    public const string Pending = "pending";
    public const string Confirmed = "confirmed";
    public const string Declined = "declined";
    public const string Abandoned = "abandoned";
}

public record Booking(Guid Id, string Status, int AmountCents);

public enum ReservationKind { Created, Existing, SoldOut, EventNotFound }

public record Reservation(ReservationKind Kind, Booking? Booking = null);

public record DueBooking(Guid Id, string Status);

public class BookingStore(NpgsqlDataSource db)
{
    // How long one request has exclusive use of a pending booking. Must exceed the payment retries.
    private static readonly TimeSpan ClaimDuration = TimeSpan.FromSeconds(30);

    // How long a seat stays reserved when the payment outcome is unknown.
    private static readonly TimeSpan PendingLifetime = TimeSpan.FromMinutes(2);

    // How long we keep looking for late charges on an abandoned booking.
    private static readonly TimeSpan LateChargeWindow = TimeSpan.FromHours(24);

    public async Task CreateSchemaAsync()
    {
        // The advisory lock stops instances that start simultaneously from colliding.
        const string sql = """
            SELECT pg_advisory_xact_lock(727274);

            CREATE TABLE IF NOT EXISTS events (
                id          uuid PRIMARY KEY,
                name        text NOT NULL,
                capacity    integer NOT NULL CHECK (capacity >= 0),
                price_cents integer NOT NULL CHECK (price_cents >= 0)
            );

            CREATE TABLE IF NOT EXISTS bookings (
                id              uuid PRIMARY KEY,
                event_id        uuid NOT NULL REFERENCES events (id),
                customer_id     text NOT NULL,
                idempotency_key text NOT NULL,
                amount_cents    integer NOT NULL,
                status          text NOT NULL
                    CHECK (status IN ('pending', 'confirmed', 'declined', 'abandoned')),
                claimed_until   timestamptz NOT NULL,
                expires_at      timestamptz NOT NULL,
                next_check_at   timestamptz,
                recheck_until   timestamptz
            );

            CREATE UNIQUE INDEX IF NOT EXISTS bookings_idempotency
                ON bookings (event_id, customer_id, idempotency_key) WHERE status <> 'abandoned';
            CREATE INDEX IF NOT EXISTS bookings_seats
                ON bookings (event_id) WHERE status IN ('pending', 'confirmed');
            CREATE INDEX IF NOT EXISTS bookings_due
                ON bookings (next_check_at) WHERE next_check_at IS NOT NULL;
            """;

        await using var connection = await db.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        await command.ExecuteNonQueryAsync();
        await transaction.CommitAsync();
    }

    public async Task<Guid> CreateEventAsync(string name, int capacity, int priceCents)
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

    public async Task<EventResponse?> GetEventAsync(Guid id)
    {
        await using var command = db.CreateCommand("""
            SELECT name, capacity, price_cents,
                   (SELECT count(*) FROM bookings WHERE event_id = @id AND status = 'confirmed')
            FROM events WHERE id = @id
            """);
        command.Parameters.AddWithValue("id", id);
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync()
            ? new EventResponse(id.ToString("N"), reader.GetString(0), reader.GetInt32(1),
                reader.GetInt32(2), checked((int)reader.GetInt64(3)))
            : null;
    }

    /// <summary>
    /// Returns the booking already made with this key, or reserves a seat for a new one.
    /// The lock on the event row serialises reservations, so an event cannot be oversold.
    /// </summary>
    public async Task<Reservation> ReserveAsync(Guid eventId, string customerId, string idempotencyKey)
    {
        await using var connection = await db.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();

        NpgsqlCommand Command(string sql)
        {
            var command = new NpgsqlCommand(sql, connection, transaction);
            command.Parameters.AddWithValue("event", eventId);
            return command;
        }

        int capacity, price;
        await using (var command = Command(
            "SELECT capacity, price_cents FROM events WHERE id = @event FOR NO KEY UPDATE"))
        await using (var reader = await command.ExecuteReaderAsync())
        {
            if (!await reader.ReadAsync())
            {
                return new(ReservationKind.EventNotFound);
            }

            capacity = reader.GetInt32(0);
            price = reader.GetInt32(1);
        }

        await using (var command = Command("""
            SELECT id, status, amount_cents FROM bookings
            WHERE event_id = @event AND customer_id = @customer AND idempotency_key = @key
              AND status <> 'abandoned'
            """))
        {
            command.Parameters.AddWithValue("customer", customerId);
            command.Parameters.AddWithValue("key", idempotencyKey);
            await using var reader = await command.ExecuteReaderAsync();
            if (await reader.ReadAsync())
            {
                return new(ReservationKind.Existing,
                    new Booking(reader.GetGuid(0), reader.GetString(1), reader.GetInt32(2)));
            }
        }

        await using (var command = Command(
            "SELECT count(*) FROM bookings WHERE event_id = @event AND status IN ('pending', 'confirmed')"))
        {
            if ((long)(await command.ExecuteScalarAsync())! >= capacity)
            {
                return new(ReservationKind.SoldOut);
            }
        }

        var booking = new Booking(Guid.CreateVersion7(), BookingStatus.Pending, price);
        await using (var command = Command("""
            INSERT INTO bookings (id, event_id, customer_id, idempotency_key, amount_cents, status,
                                  claimed_until, expires_at, next_check_at)
            VALUES (@id, @event, @customer, @key, @amount, 'pending',
                    clock_timestamp() + @claim, clock_timestamp() + @lifetime, clock_timestamp() + @lifetime)
            """))
        {
            command.Parameters.AddWithValue("id", booking.Id);
            command.Parameters.AddWithValue("customer", customerId);
            command.Parameters.AddWithValue("key", idempotencyKey);
            command.Parameters.AddWithValue("amount", price);
            command.Parameters.AddWithValue("claim", ClaimDuration);
            command.Parameters.AddWithValue("lifetime", PendingLifetime);
            await command.ExecuteNonQueryAsync();
        }

        await transaction.CommitAsync();
        return new(ReservationKind.Created, booking);
    }

    public async Task<bool> TryClaimAsync(Guid id)
    {
        await using var command = db.CreateCommand("""
            UPDATE bookings
            SET claimed_until = clock_timestamp() + @claim,
                expires_at = clock_timestamp() + @lifetime,
                next_check_at = clock_timestamp() + @lifetime
            WHERE id = @id AND status = 'pending' AND claimed_until <= clock_timestamp()
            """);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("claim", ClaimDuration);
        command.Parameters.AddWithValue("lifetime", PendingLifetime);
        return await command.ExecuteNonQueryAsync() == 1;
    }

    public Task ReleaseClaimAsync(Guid id) => ExecuteAsync(
        "UPDATE bookings SET claimed_until = clock_timestamp() WHERE id = @id AND status = 'pending'", id);

    public async Task<bool> TryConfirmAsync(Guid id) => await ExecuteAsync("""
        UPDATE bookings SET status = 'confirmed', next_check_at = NULL
        WHERE id = @id AND status IN ('pending', 'confirmed')
        """, id) == 1;

    public Task MarkDeclinedAsync(Guid id) => ExecuteAsync(
        "UPDATE bookings SET status = 'declined', next_check_at = NULL WHERE id = @id AND status = 'pending'", id);

    public async Task<IReadOnlyList<DueBooking>> GetDueAsync(CancellationToken ct)
    {
        await using var command = db.CreateCommand("""
            SELECT id, status FROM bookings
            WHERE next_check_at <= clock_timestamp()
            ORDER BY next_check_at LIMIT 50
            """);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var due = new List<DueBooking>();
        while (await reader.ReadAsync(ct))
        {
            due.Add(new DueBooking(reader.GetGuid(0), reader.GetString(1)));
        }

        return due;
    }

    /// <summary>Frees the seat, unless a request has picked the booking up again.</summary>
    public async Task AbandonAsync(Guid id)
    {
        await using var command = db.CreateCommand("""
            UPDATE bookings
            SET status = 'abandoned',
                recheck_until = clock_timestamp() + @window,
                next_check_at = clock_timestamp() + interval '30 seconds'
            WHERE id = @id AND status = 'pending'
              AND expires_at <= clock_timestamp() AND claimed_until <= clock_timestamp()
            """);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("window", LateChargeWindow);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>Tries again later; used when a check could not be completed.</summary>
    public Task PostponeCheckAsync(Guid id) => ExecuteAsync("""
        UPDATE bookings SET next_check_at = clock_timestamp() + interval '30 seconds'
        WHERE id = @id AND next_check_at <= clock_timestamp()
        """, id);

    /// <summary>Called after a successful check of an abandoned booking.</summary>
    public Task ScheduleLateChargeCheckAsync(Guid id) => ExecuteAsync("""
        UPDATE bookings
        SET next_check_at = CASE WHEN recheck_until > clock_timestamp()
                                 THEN clock_timestamp() + interval '1 minute' END
        WHERE id = @id AND status = 'abandoned'
        """, id);

    private async Task<int> ExecuteAsync(string sql, Guid id)
    {
        await using var command = db.CreateCommand(sql);
        command.Parameters.AddWithValue("id", id);
        return await command.ExecuteNonQueryAsync();
    }
}
