using Npgsql;

namespace BookingService;

public static class SchemaInitializer
{
    public static async Task InitializeAsync(NpgsqlDataSource db)
    {
        await using var conn = await db.OpenConnectionAsync();

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS events (
                event_id    UUID        PRIMARY KEY DEFAULT gen_random_uuid(),
                name        TEXT        NOT NULL,
                capacity    INT         NOT NULL,
                price_cents INT         NOT NULL
            );

            CREATE TABLE IF NOT EXISTS bookings (
                booking_id  UUID        PRIMARY KEY DEFAULT gen_random_uuid(),
                event_id    UUID        NOT NULL REFERENCES events(event_id),
                customer_id TEXT        NOT NULL,
                status      TEXT        NOT NULL,
                charge_id   TEXT,
                created_at  TIMESTAMPTZ NOT NULL DEFAULT now()
            );

            CREATE INDEX IF NOT EXISTS idx_bookings_event_status
                ON bookings(event_id, status);

            CREATE TABLE IF NOT EXISTS idempotency_keys (
                idempotency_key TEXT        PRIMARY KEY,
                event_id        UUID        NOT NULL,
                booking_id      UUID,
                status          TEXT        NOT NULL,
                response_status INT,
                response_body   TEXT,
                created_at      TIMESTAMPTZ NOT NULL DEFAULT now()
            );
            """;

        await cmd.ExecuteNonQueryAsync();
    }
}
