using Npgsql;

public static class DatabaseSchema
{
    // Arbitrary application-wide key: serializes schema creation when both instances start together.
    private const long InitLockKey = 727274;

    private static readonly string[] Statements =
    [
        """
        CREATE TABLE IF NOT EXISTS events (
            event_id     uuid PRIMARY KEY,
            name         text NOT NULL,
            capacity     integer NOT NULL CHECK (capacity > 0),
            price_cents  integer NOT NULL CHECK (price_cents >= 0)
        )
        """,
        """
        CREATE TABLE IF NOT EXISTS bookings (
            booking_id       uuid PRIMARY KEY,
            idempotency_key  text NOT NULL UNIQUE,
            event_id         uuid NOT NULL REFERENCES events (event_id),
            customer_id      text NOT NULL,
            status           text NOT NULL CHECK (status IN ('pending', 'confirmed', 'declined', 'sold_out', 'abandoned')),
            charge_id        text NULL,
            lease_expires_at timestamptz NOT NULL,
            created_at       timestamptz NOT NULL DEFAULT now()
        )
        """,
        "CREATE INDEX IF NOT EXISTS ix_bookings_event_status ON bookings (event_id, status)",
        "CREATE INDEX IF NOT EXISTS ix_bookings_pending_lease ON bookings (lease_expires_at) WHERE status = 'pending'",
    ];

    public static async Task EnsureCreatedAsync(NpgsqlDataSource dataSource, CancellationToken ct = default)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        await using (var lockCmd = new NpgsqlCommand($"SELECT pg_advisory_xact_lock({InitLockKey})", conn, tx))
        {
            await lockCmd.ExecuteNonQueryAsync(ct);
        }

        foreach (var sql in Statements)
        {
            await using var cmd = new NpgsqlCommand(sql, conn, tx);
            await cmd.ExecuteNonQueryAsync(ct);
        }

        await tx.CommitAsync(ct);
    }
}
