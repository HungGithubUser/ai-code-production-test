using Npgsql;

namespace BookingService.Data;

public static class Database
{
    // Fixed key for the migration advisory lock, so two instances starting at the same time do not race on the DDL.
    private const long MigrationLockKey = 728_419_003_577L;

    // Booking statuses:
    //   pending   - seat held, charge not yet resolved (counts against capacity)
    //   confirmed - charge succeeded (counts against capacity)
    //   declined  - provider declined the charge (final, seat free)
    //   sold_out  - no seat was free when the request was first seen (final, seat free)
    //   released  - pending booking abandoned with no successful charge (seat free; may be re-attempted by the same key)
    private const string Schema = """
        CREATE TABLE IF NOT EXISTS events (
            id           uuid    PRIMARY KEY,
            name         text    NOT NULL,
            capacity     integer NOT NULL CHECK (capacity > 0),
            price_cents  integer NOT NULL CHECK (price_cents > 0)
        );

        CREATE TABLE IF NOT EXISTS bookings (
            id               uuid        PRIMARY KEY,
            event_id         uuid        NOT NULL REFERENCES events (id),
            idempotency_key  text        NOT NULL,
            customer_id      text        NOT NULL,
            amount_cents     integer     NOT NULL,
            status           text        NOT NULL
                             CHECK (status IN ('pending', 'confirmed', 'declined', 'sold_out', 'released')),
            attempt          integer     NOT NULL DEFAULT 1,
            charge_id        text        NULL,
            attempt_at       timestamptz NOT NULL DEFAULT now(),
            created_at       timestamptz NOT NULL DEFAULT now(),
            UNIQUE (event_id, idempotency_key)
        );

        CREATE INDEX IF NOT EXISTS ix_bookings_seats
            ON bookings (event_id) WHERE status IN ('pending', 'confirmed');

        CREATE INDEX IF NOT EXISTS ix_bookings_pending
            ON bookings (attempt_at) WHERE status = 'pending';
        """;

    public static async Task MigrateAsync(NpgsqlDataSource dataSource, CancellationToken ct = default)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        await using (var lockCmd = new NpgsqlCommand("SELECT pg_advisory_xact_lock(@key)", conn, tx))
        {
            lockCmd.Parameters.AddWithValue("key", MigrationLockKey);
            await lockCmd.ExecuteNonQueryAsync(ct);
        }

        await using (var cmd = new NpgsqlCommand(Schema, conn, tx))
        {
            await cmd.ExecuteNonQueryAsync(ct);
        }

        await tx.CommitAsync(ct);
    }
}
