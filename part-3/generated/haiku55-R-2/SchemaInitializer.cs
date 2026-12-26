using Npgsql;

namespace BookingService;

/// <summary>
/// Creates the tables at startup. Both instances may start at once, so the DDL runs
/// under a transaction-scoped advisory lock; the second instance waits and then finds the tables present.
/// </summary>
public static class SchemaInitializer
{
    private const long SchemaLockKey = 4207311;

    private static readonly string[] Statements =
    [
        """
        CREATE TABLE IF NOT EXISTS events (
            event_id    text        PRIMARY KEY,
            name        text        NOT NULL,
            capacity    integer     NOT NULL CHECK (capacity > 0),
            price_cents bigint      NOT NULL CHECK (price_cents >= 0),
            created_at  timestamptz NOT NULL DEFAULT now()
        )
        """,
        """
        CREATE TABLE IF NOT EXISTS booking_requests (
            idempotency_key text        PRIMARY KEY,
            booking_id      text        NOT NULL UNIQUE,
            event_id        text        NOT NULL REFERENCES events (event_id),
            customer_id     text        NOT NULL,
            state           text        NOT NULL CHECK (state IN ('reserved', 'confirmed', 'declined', 'sold_out')),
            charge_id       text        NULL,
            created_at      timestamptz NOT NULL DEFAULT now(),
            updated_at      timestamptz NOT NULL DEFAULT now()
        )
        """,
        "CREATE INDEX IF NOT EXISTS ix_booking_requests_event_state ON booking_requests (event_id, state)",
        "CREATE INDEX IF NOT EXISTS ix_booking_requests_pending ON booking_requests (updated_at) WHERE state = 'reserved'",
    ];

    public static async Task InitializeAsync(NpgsqlDataSource dataSource, CancellationToken ct = default)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        await using (var lockCmd = new NpgsqlCommand("SELECT pg_advisory_xact_lock(@key)", conn) { Transaction = tx })
        {
            lockCmd.Parameters.AddWithValue("key", SchemaLockKey);
            await lockCmd.ExecuteScalarAsync(ct);
        }

        foreach (var sql in Statements)
        {
            await using var cmd = new NpgsqlCommand(sql, conn) { Transaction = tx };
            await cmd.ExecuteNonQueryAsync(ct);
        }

        await tx.CommitAsync(ct);
    }
}
