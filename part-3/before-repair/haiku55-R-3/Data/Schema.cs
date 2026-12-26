using Npgsql;

namespace BookingService.Data;

public static class Schema
{
    // Arbitrary constant. Both instances take this session lock while creating tables, so they cannot race.
    private const long MigrationLockKey = 720_415_001;

    private static readonly string[] Statements =
    [
        """
        CREATE TABLE IF NOT EXISTS events (
            event_id     uuid PRIMARY KEY,
            name         text NOT NULL,
            capacity     integer NOT NULL CHECK (capacity > 0),
            price_cents  integer NOT NULL CHECK (price_cents >= 0),
            created_at   timestamptz NOT NULL DEFAULT now()
        )
        """,
        """
        CREATE TABLE IF NOT EXISTS bookings (
            booking_id       uuid PRIMARY KEY,
            event_id         uuid NOT NULL REFERENCES events (event_id),
            customer_id      text NOT NULL,
            amount_cents     integer NOT NULL,
            idempotency_key  text NOT NULL UNIQUE,
            status           text NOT NULL CHECK (status IN ('pending', 'confirmed', 'declined', 'sold_out')),
            charge_id        text NULL,
            lease_until      timestamptz NULL,
            created_at       timestamptz NOT NULL DEFAULT now(),
            updated_at       timestamptz NOT NULL DEFAULT now()
        )
        """,
        // Seat counting: pending and confirmed bookings hold a seat.
        """
        CREATE INDEX IF NOT EXISTS ix_bookings_event_holding
            ON bookings (event_id)
            WHERE status IN ('pending', 'confirmed')
        """,
        // Sweeper: finds pending bookings whose lease has expired.
        """
        CREATE INDEX IF NOT EXISTS ix_bookings_pending
            ON bookings (lease_until, created_at)
            WHERE status = 'pending'
        """,
    ];

    public static async Task EnsureCreatedAsync(NpgsqlDataSource dataSource, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);

        await using (var lockCmd = new NpgsqlCommand("SELECT pg_advisory_lock(@key)", conn))
        {
            lockCmd.Parameters.AddWithValue("key", MigrationLockKey);
            await lockCmd.ExecuteNonQueryAsync(ct);
        }

        try
        {
            foreach (var sql in Statements)
            {
                await using var cmd = new NpgsqlCommand(sql, conn);
                await cmd.ExecuteNonQueryAsync(ct);
            }
        }
        finally
        {
            await using var unlock = new NpgsqlCommand("SELECT pg_advisory_unlock(@key)", conn);
            unlock.Parameters.AddWithValue("key", MigrationLockKey);
            await unlock.ExecuteNonQueryAsync(ct);
        }
    }
}
