using Dapper;
using Npgsql;

namespace BookingService;

static class SchemaInitializer
{
    public static async Task InitializeAsync(NpgsqlDataSource dataSource)
    {
        await using var conn = await dataSource.OpenConnectionAsync();
        await conn.ExecuteAsync("""
            CREATE TABLE IF NOT EXISTS events (
                event_id    UUID    PRIMARY KEY DEFAULT gen_random_uuid(),
                name        TEXT    NOT NULL,
                capacity    INTEGER NOT NULL,
                price_cents INTEGER NOT NULL
            );

            CREATE TABLE IF NOT EXISTS bookings (
                booking_id      UUID        PRIMARY KEY DEFAULT gen_random_uuid(),
                event_id        UUID        NOT NULL REFERENCES events(event_id),
                customer_id     TEXT        NOT NULL,
                status          TEXT        NOT NULL,
                idempotency_key TEXT        NOT NULL,
                charge_id       TEXT,
                created_at      TIMESTAMPTZ NOT NULL DEFAULT NOW(),
                CONSTRAINT bookings_idempotency_key_unique UNIQUE (idempotency_key)
            );

            CREATE INDEX IF NOT EXISTS bookings_event_id_status_idx
                ON bookings (event_id, status);
            """);
    }
}
