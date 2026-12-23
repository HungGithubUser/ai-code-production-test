using Npgsql;

namespace BookingService;

public static class Schema
{
    // events.seats_taken counts confirmed AND pending bookings. A seat is taken before the customer
    // is charged, so a successful payment always has a seat waiting for it.
    private const string Sql = """
        CREATE TABLE IF NOT EXISTS events (
            id          uuid    PRIMARY KEY,
            name        text    NOT NULL,
            capacity    integer NOT NULL CHECK (capacity >= 0),
            price_cents bigint  NOT NULL CHECK (price_cents >= 0),
            seats_taken integer NOT NULL DEFAULT 0,
            CHECK (seats_taken >= 0 AND seats_taken <= capacity)
        );

        CREATE TABLE IF NOT EXISTS bookings (
            id              uuid        PRIMARY KEY,
            idempotency_key text        NOT NULL UNIQUE,
            event_id        uuid        NOT NULL REFERENCES events (id),
            customer_id     text        NOT NULL,
            amount_cents    bigint      NOT NULL,
            status          text        NOT NULL CHECK (status IN ('pending', 'confirmed', 'declined', 'sold_out')),
            charge_id       text,
            attempts        integer     NOT NULL DEFAULT 0,
            lock_token      uuid,
            locked_until    timestamptz,
            next_attempt_at timestamptz NOT NULL,
            verify_after    timestamptz,
            created_at      timestamptz NOT NULL DEFAULT now()
        );

        CREATE INDEX IF NOT EXISTS bookings_confirmed ON bookings (event_id) WHERE status = 'confirmed';
        CREATE INDEX IF NOT EXISTS bookings_pending ON bookings (next_attempt_at) WHERE status = 'pending';
        CREATE INDEX IF NOT EXISTS bookings_verify ON bookings (verify_after) WHERE verify_after IS NOT NULL;
        """;

    public static async Task CreateAsync(NpgsqlDataSource db)
    {
        await using var connection = await db.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();

        // Both instances may start at once; concurrent CREATE ... IF NOT EXISTS can still fail.
        await using (var command = new NpgsqlCommand("SELECT pg_advisory_xact_lock(727274001)", connection, transaction))
            await command.ExecuteNonQueryAsync();

        await using (var command = new NpgsqlCommand(Sql, connection, transaction))
            await command.ExecuteNonQueryAsync();

        await transaction.CommitAsync();
    }
}
