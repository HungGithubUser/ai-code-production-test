using Npgsql;

namespace BookingService;

public static class Database
{
    // events.seats_taken counts seats held by pending AND confirmed bookings. The CHECK constraint
    // and the conditional UPDATE in BookingStore make overselling impossible.
    private const string Schema = """
        CREATE TABLE IF NOT EXISTS events (
            id          uuid PRIMARY KEY,
            name        text NOT NULL,
            capacity    integer NOT NULL CHECK (capacity >= 0),
            price_cents bigint NOT NULL CHECK (price_cents >= 0),
            seats_taken integer NOT NULL DEFAULT 0,
            CHECK (seats_taken >= 0 AND seats_taken <= capacity)
        );

        CREATE TABLE IF NOT EXISTS bookings (
            id              uuid PRIMARY KEY,
            event_id        uuid NOT NULL REFERENCES events (id),
            customer_id     text NOT NULL,
            idempotency_key text NOT NULL,
            status          text NOT NULL
                            CHECK (status IN ('pending', 'confirmed', 'declined', 'sold_out', 'expired')),
            amount_cents    bigint NOT NULL,
            charge_id       text,
            created_at      timestamptz NOT NULL DEFAULT now(),
            last_attempt_at timestamptz,
            closed_at       timestamptz,
            next_check_at   timestamptz,
            lease_until     timestamptz NOT NULL DEFAULT '-infinity',
            lease_token     uuid,
            UNIQUE (event_id, customer_id, idempotency_key)
        );

        CREATE INDEX IF NOT EXISTS bookings_due ON bookings (next_check_at) WHERE next_check_at IS NOT NULL;
        CREATE INDEX IF NOT EXISTS bookings_confirmed ON bookings (event_id) WHERE status = 'confirmed';

        CREATE TABLE IF NOT EXISTS refunds (
            charge_id    text PRIMARY KEY,
            booking_id   uuid NOT NULL REFERENCES bookings (id),
            requested_at timestamptz NOT NULL DEFAULT now(),
            completed_at timestamptz
        );
        """;

    public static async Task InitializeAsync(NpgsqlDataSource db)
    {
        await using var connection = await db.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();

        // Instances may start at the same moment; CREATE ... IF NOT EXISTS alone can still collide.
        await using (var lockCommand = new NpgsqlCommand("SELECT pg_advisory_xact_lock(727274001)", connection, transaction))
        {
            await lockCommand.ExecuteNonQueryAsync();
        }

        await using (var command = new NpgsqlCommand(Schema, connection, transaction))
        {
            await command.ExecuteNonQueryAsync();
        }

        await transaction.CommitAsync();
    }

    /// <summary>Re-runs a whole transaction that PostgreSQL aborted because of concurrency.</summary>
    public static async Task<T> RetryOnConflictAsync<T>(Func<Task<T>> action)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await action();
            }
            catch (PostgresException e) when (attempt < 5 &&
                e.SqlState is PostgresErrorCodes.SerializationFailure or PostgresErrorCodes.DeadlockDetected)
            {
                await Task.Delay(Random.Shared.Next(10, 50) * attempt);
            }
        }
    }
}
