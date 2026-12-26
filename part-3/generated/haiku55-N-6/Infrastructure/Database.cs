using Npgsql;

namespace BookingService.Infrastructure;

/// <summary>Creates the schema at startup. Safe to run from several instances at once.</summary>
public sealed class Database(NpgsqlDataSource dataSource)
{
    // Arbitrary constant identifying this service's schema lock in PostgreSQL.
    private const long SchemaLockKey = 7250118001L;

    private const string Schema = """
        CREATE TABLE IF NOT EXISTS events (
            id          uuid PRIMARY KEY,
            name        text NOT NULL,
            capacity    integer NOT NULL CHECK (capacity >= 1),
            price_cents integer NOT NULL CHECK (price_cents >= 0),
            created_at  timestamptz NOT NULL DEFAULT now()
        );

        CREATE TABLE IF NOT EXISTS bookings (
            id              uuid PRIMARY KEY,
            event_id        uuid NOT NULL REFERENCES events (id),
            customer_id     text NOT NULL,
            idempotency_key text NOT NULL UNIQUE,
            status          text NOT NULL CHECK (status IN ('reserved', 'confirmed', 'declined', 'sold_out', 'abandoned')),
            charge_id       text NULL,
            created_at      timestamptz NOT NULL DEFAULT now(),
            updated_at      timestamptz NOT NULL DEFAULT now()
        );

        CREATE INDEX IF NOT EXISTS bookings_seats_idx
            ON bookings (event_id) WHERE status IN ('reserved', 'confirmed');

        CREATE INDEX IF NOT EXISTS bookings_stale_idx
            ON bookings (updated_at) WHERE status IN ('reserved', 'abandoned');
        """;

    public async Task InitializeAsync(CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);

        await using (var takeLock = new NpgsqlCommand("SELECT pg_advisory_lock(@key)", conn))
        {
            takeLock.Parameters.AddWithValue("key", SchemaLockKey);
            await takeLock.ExecuteNonQueryAsync(ct);
        }

        try
        {
            await using var ddl = new NpgsqlCommand(Schema, conn);
            await ddl.ExecuteNonQueryAsync(ct);
        }
        finally
        {
            await using var releaseLock = new NpgsqlCommand("SELECT pg_advisory_unlock(@key)", conn);
            releaseLock.Parameters.AddWithValue("key", SchemaLockKey);
            await releaseLock.ExecuteNonQueryAsync(CancellationToken.None);
        }
    }
}
