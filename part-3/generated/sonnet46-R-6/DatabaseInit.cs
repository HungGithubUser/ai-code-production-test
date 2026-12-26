using Npgsql;

public static class DatabaseInit
{
    public static async Task InitializeAsync(NpgsqlDataSource dataSource)
    {
        await using var conn = await dataSource.OpenConnectionAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS events (
                event_id    UUID        PRIMARY KEY DEFAULT gen_random_uuid(),
                name        TEXT        NOT NULL,
                capacity    INTEGER     NOT NULL CHECK (capacity > 0),
                price_cents INTEGER     NOT NULL CHECK (price_cents >= 0)
            );

            CREATE TABLE IF NOT EXISTS bookings (
                booking_id      UUID        PRIMARY KEY DEFAULT gen_random_uuid(),
                event_id        UUID        NOT NULL REFERENCES events(event_id),
                customer_id     TEXT        NOT NULL,
                status          TEXT        NOT NULL,
                charge_id       TEXT,
                idempotency_key TEXT        NOT NULL UNIQUE,
                created_at      TIMESTAMPTZ NOT NULL DEFAULT NOW()
            );

            CREATE INDEX IF NOT EXISTS idx_bookings_event_status
                ON bookings (event_id, status);
            """;
        await cmd.ExecuteNonQueryAsync();
    }
}
