namespace BookingService;

using Npgsql;

public static class DatabaseInitializer
{
    public static async Task InitializeAsync(NpgsqlDataSource db)
    {
        await using var cmd = db.CreateCommand("""
            CREATE TABLE IF NOT EXISTS events (
                event_id    UUID        PRIMARY KEY DEFAULT gen_random_uuid(),
                name        TEXT        NOT NULL,
                capacity    INTEGER     NOT NULL,
                price_cents INTEGER     NOT NULL
            );

            CREATE TABLE IF NOT EXISTS bookings (
                booking_id      UUID        PRIMARY KEY DEFAULT gen_random_uuid(),
                event_id        UUID        NOT NULL REFERENCES events(event_id),
                customer_id     TEXT        NOT NULL,
                status          TEXT        NOT NULL,
                charge_id       TEXT,
                idempotency_key TEXT        NOT NULL,
                created_at      TIMESTAMPTZ NOT NULL DEFAULT NOW()
            );

            CREATE UNIQUE INDEX IF NOT EXISTS idx_bookings_idempotency_key
                ON bookings(idempotency_key);

            CREATE INDEX IF NOT EXISTS idx_bookings_event_status
                ON bookings(event_id, status);

            CREATE TABLE IF NOT EXISTS idempotency_records (
                idempotency_key TEXT    PRIMARY KEY,
                response_status INTEGER NOT NULL,
                response_body   TEXT    NOT NULL,
                created_at      TIMESTAMPTZ NOT NULL DEFAULT NOW()
            );
            """);
        await cmd.ExecuteNonQueryAsync();
    }
}
