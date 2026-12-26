using Dapper;
using Npgsql;

namespace BookingService;

static class Schema
{
    public static async Task CreateAsync(NpgsqlDataSource ds)
    {
        await using var conn = await ds.OpenConnectionAsync();
        await conn.ExecuteAsync("""
            CREATE TABLE IF NOT EXISTS events (
                id          UUID    PRIMARY KEY DEFAULT gen_random_uuid(),
                name        TEXT    NOT NULL,
                capacity    INTEGER NOT NULL,
                price_cents INTEGER NOT NULL
            );

            CREATE TABLE IF NOT EXISTS bookings (
                id               UUID        PRIMARY KEY DEFAULT gen_random_uuid(),
                event_id         UUID        NOT NULL REFERENCES events(id),
                customer_id      TEXT        NOT NULL,
                idempotency_key  TEXT        NOT NULL,
                status           TEXT        NOT NULL DEFAULT 'pending',
                charge_id        TEXT,
                created_at       TIMESTAMPTZ NOT NULL DEFAULT NOW(),
                CONSTRAINT uq_bookings_idempotency UNIQUE (idempotency_key)
            );
            """);
    }
}
