using Npgsql;

namespace BookingService;

public static class DbSchema
{
    public static async Task InitializeAsync(NpgsqlDataSource dataSource)
    {
        await using var conn = await dataSource.OpenConnectionAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            CREATE TABLE IF NOT EXISTS events (
                id UUID PRIMARY KEY DEFAULT gen_random_uuid(),
                name TEXT NOT NULL,
                capacity INTEGER NOT NULL CHECK (capacity > 0),
                price_cents INTEGER NOT NULL CHECK (price_cents >= 0),
                seats_booked INTEGER NOT NULL DEFAULT 0 CHECK (seats_booked >= 0)
            );

            CREATE TABLE IF NOT EXISTS bookings (
                id UUID PRIMARY KEY,
                event_id UUID NOT NULL REFERENCES events(id),
                customer_id TEXT NOT NULL,
                status TEXT NOT NULL,
                charge_id TEXT,
                created_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
            );

            CREATE TABLE IF NOT EXISTS idempotency_keys (
                key TEXT PRIMARY KEY,
                booking_id UUID NOT NULL,
                http_status INTEGER,
                response_json TEXT,
                created_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
            );
        ";
        await cmd.ExecuteNonQueryAsync();
    }
}
