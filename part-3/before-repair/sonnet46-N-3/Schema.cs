namespace BookingService;

using Dapper;
using Npgsql;

static class Schema
{
    public static async Task InitializeAsync(NpgsqlDataSource dataSource)
    {
        await using var conn = await dataSource.OpenConnectionAsync();
        await conn.ExecuteAsync("""
            CREATE TABLE IF NOT EXISTS events (
                event_id     UUID    PRIMARY KEY DEFAULT gen_random_uuid(),
                name         TEXT    NOT NULL,
                capacity     INTEGER NOT NULL CHECK (capacity > 0),
                price_cents  INTEGER NOT NULL CHECK (price_cents >= 0),
                seats_booked INTEGER NOT NULL DEFAULT 0
            );

            CREATE TABLE IF NOT EXISTS bookings (
                booking_id      UUID        PRIMARY KEY DEFAULT gen_random_uuid(),
                event_id        UUID        NOT NULL REFERENCES events(event_id),
                customer_id     TEXT        NOT NULL,
                status          TEXT        NOT NULL,
                charge_id       TEXT,
                idempotency_key TEXT        NOT NULL,
                created_at      TIMESTAMPTZ NOT NULL DEFAULT NOW(),
                CONSTRAINT uq_booking_idempotency_key UNIQUE (idempotency_key)
            );
            """);
    }
}
