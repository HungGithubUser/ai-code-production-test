namespace BookingService;

using Npgsql;

static class Schema
{
    public static async Task CreateAsync(NpgsqlDataSource ds)
    {
        await using var conn = await ds.OpenConnectionAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS events (
                id          UUID PRIMARY KEY,
                name        TEXT    NOT NULL,
                capacity    INTEGER NOT NULL,
                price_cents INTEGER NOT NULL
            );

            CREATE TABLE IF NOT EXISTS bookings (
                id          UUID PRIMARY KEY,
                event_id    UUID        NOT NULL REFERENCES events(id),
                customer_id TEXT        NOT NULL,
                status      TEXT        NOT NULL,
                created_at  TIMESTAMPTZ NOT NULL DEFAULT NOW()
            );

            CREATE INDEX IF NOT EXISTS ix_bookings_event_status
                ON bookings(event_id, status, created_at);

            CREATE TABLE IF NOT EXISTS idempotency_requests (
                key           TEXT PRIMARY KEY,
                booking_id    UUID,
                http_status   INTEGER,
                response_body TEXT,
                created_at    TIMESTAMPTZ NOT NULL DEFAULT NOW()
            );
            """;
        await cmd.ExecuteNonQueryAsync();
    }
}
