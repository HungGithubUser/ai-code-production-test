using Npgsql;

public static class Schema
{
    // Arbitrary constant; only used to serialise schema creation across instances.
    private const long SchemaLockId = 815220001;

    private static readonly string[] Statements =
    {
        @"CREATE TABLE IF NOT EXISTS events (
            id          uuid PRIMARY KEY,
            name        text NOT NULL,
            capacity    integer NOT NULL CHECK (capacity > 0),
            price_cents integer NOT NULL CHECK (price_cents > 0))",

        // One row per client Idempotency-Key. A booking holds a seat while 'pending' or 'confirmed'.
        @"CREATE TABLE IF NOT EXISTS bookings (
            id              uuid PRIMARY KEY,
            event_id        uuid NOT NULL REFERENCES events (id),
            customer_id     text NOT NULL,
            idempotency_key text NOT NULL UNIQUE,
            status          text NOT NULL CHECK (status IN ('pending', 'confirmed', 'declined', 'sold_out', 'failed')),
            attempt         integer NOT NULL DEFAULT 1,
            charge_id       text NULL,
            lease_owner     text NULL,
            lease_until     timestamptz NULL,
            created_at      timestamptz NOT NULL DEFAULT now())",

        "CREATE INDEX IF NOT EXISTS bookings_event_status_idx ON bookings (event_id, status)",
        "CREATE INDEX IF NOT EXISTS bookings_pending_idx ON bookings (created_at) WHERE status = 'pending'",
    };

    public static async Task EnsureAsync(NpgsqlDataSource db, CancellationToken ct)
    {
        await using var conn = await db.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        await using (var lockCmd = new NpgsqlCommand("SELECT pg_advisory_xact_lock(@id)", conn, tx))
        {
            lockCmd.Parameters.AddWithValue("id", SchemaLockId);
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
