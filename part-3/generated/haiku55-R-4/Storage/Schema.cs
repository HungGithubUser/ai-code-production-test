using Npgsql;

namespace BookingService.Storage;

/// <summary>
/// Creates the tables at startup. Two instances may start at the same time, so the DDL
/// runs under a session-level advisory lock to avoid racing on CREATE TABLE.
/// </summary>
public static class Schema
{
    private const long SchemaLockId = 727_001;

    private const string Ddl = """
        CREATE TABLE IF NOT EXISTS events (
            event_id     text PRIMARY KEY,
            name         text NOT NULL,
            capacity     integer NOT NULL CHECK (capacity >= 1),
            price_cents  bigint NOT NULL CHECK (price_cents >= 1)
        );

        CREATE TABLE IF NOT EXISTS booking_requests (
            idempotency_key  text PRIMARY KEY,
            booking_id       text NOT NULL UNIQUE,
            event_id         text NOT NULL REFERENCES events (event_id),
            customer_id      text NOT NULL,
            amount_cents     bigint NOT NULL,
            status           text NOT NULL CHECK (status IN ('pending', 'confirmed', 'declined', 'sold_out')),
            charge_id        text NULL,
            charge_attempt   integer NOT NULL DEFAULT 1,
            lease_until      timestamptz NULL,
            created_at       timestamptz NOT NULL DEFAULT now(),
            updated_at       timestamptz NOT NULL DEFAULT now()
        );

        CREATE INDEX IF NOT EXISTS booking_requests_seats_idx
            ON booking_requests (event_id, status);

        CREATE INDEX IF NOT EXISTS booking_requests_pending_idx
            ON booking_requests (lease_until) WHERE status = 'pending';
        """;

    public static async Task EnsureCreatedAsync(NpgsqlDataSource dataSource, CancellationToken ct = default)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);

        await using (var lockCmd = new NpgsqlCommand("SELECT pg_advisory_lock(@id)", conn))
        {
            lockCmd.Parameters.AddWithValue("id", SchemaLockId);
            await lockCmd.ExecuteNonQueryAsync(ct);
        }

        try
        {
            await using var cmd = new NpgsqlCommand(Ddl, conn);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally
        {
            await using var unlockCmd = new NpgsqlCommand("SELECT pg_advisory_unlock(@id)", conn);
            unlockCmd.Parameters.AddWithValue("id", SchemaLockId);
            await unlockCmd.ExecuteNonQueryAsync(ct);
        }
    }
}
