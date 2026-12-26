using Npgsql;

/// <summary>
/// Creates the schema at startup. Several instances may start at the same time,
/// so the DDL runs under a transaction-scoped advisory lock.
/// </summary>
public static class Database
{
    private const long SchemaLockKey = 7311204913L;

    private const string SchemaSql = """
        CREATE TABLE IF NOT EXISTS events (
            id          uuid PRIMARY KEY,
            name        text NOT NULL,
            capacity    integer NOT NULL CHECK (capacity > 0),
            price_cents integer NOT NULL CHECK (price_cents >= 0)
        );

        CREATE TABLE IF NOT EXISTS booking_requests (
            id               uuid PRIMARY KEY,
            event_id         uuid NOT NULL REFERENCES events (id),
            idempotency_key  text NOT NULL,
            customer_id      text NOT NULL,
            amount_cents     integer NOT NULL,
            status           text NOT NULL CHECK (status IN ('pending', 'confirmed', 'payment_declined', 'sold_out')),
            provider_attempt integer NOT NULL DEFAULT 0,
            charge_id        text NULL,
            created_at       timestamptz NOT NULL DEFAULT now(),
            UNIQUE (event_id, idempotency_key)
        );
        """;

    public static async Task InitializeAsync(NpgsqlDataSource dataSource)
    {
        await using var conn = await dataSource.OpenConnectionAsync();
        await using var tx = await conn.BeginTransactionAsync();

        await using (var lockCmd = new NpgsqlCommand("SELECT pg_advisory_xact_lock(@key)", conn, tx))
        {
            lockCmd.Parameters.AddWithValue("key", SchemaLockKey);
            await lockCmd.ExecuteNonQueryAsync();
        }

        await using (var schemaCmd = new NpgsqlCommand(SchemaSql, conn, tx))
        {
            await schemaCmd.ExecuteNonQueryAsync();
        }

        await tx.CommitAsync();
    }
}
