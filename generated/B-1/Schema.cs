using Npgsql;

namespace BookingService;

public static class Schema
{
    // The advisory lock serializes startup: two instances running
    // CREATE TABLE IF NOT EXISTS at the same moment can otherwise both fail.
    private const string Sql = """
        SELECT pg_advisory_xact_lock(727001);

        CREATE TABLE IF NOT EXISTS events (
            id          uuid    PRIMARY KEY,
            name        text    NOT NULL,
            capacity    integer NOT NULL CHECK (capacity >= 0),
            price_cents bigint  NOT NULL CHECK (price_cents >= 0),
            -- Confirmed bookings plus bookings whose payment is still undecided.
            seats_held  integer NOT NULL DEFAULT 0,
            CONSTRAINT seats_within_capacity CHECK (seats_held >= 0 AND seats_held <= capacity)
        );

        CREATE TABLE IF NOT EXISTS bookings (
            id              uuid        PRIMARY KEY,
            key_hash        bytea       NOT NULL UNIQUE,
            idempotency_key text        NOT NULL,
            event_id        uuid        NOT NULL REFERENCES events (id),
            customer_id     text        NOT NULL,
            amount_cents    bigint      NOT NULL,
            status          text        NOT NULL
                            CHECK (status IN ('pending', 'confirmed', 'declined', 'sold_out')),
            charge_id       text        NULL,
            created_at      timestamptz NOT NULL DEFAULT now(),
            last_attempt_at timestamptz NOT NULL DEFAULT now(),
            locked_until    timestamptz NOT NULL,
            lease_token     uuid        NOT NULL
        );

        CREATE INDEX IF NOT EXISTS bookings_confirmed ON bookings (event_id) WHERE status = 'confirmed';
        CREATE INDEX IF NOT EXISTS bookings_pending ON bookings (last_attempt_at) WHERE status = 'pending';
        """;

    public static async Task CreateAsync(NpgsqlDataSource dataSource)
    {
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using var command = new NpgsqlCommand(Sql, connection, transaction);
        await command.ExecuteNonQueryAsync();
        await transaction.CommitAsync();
    }
}
