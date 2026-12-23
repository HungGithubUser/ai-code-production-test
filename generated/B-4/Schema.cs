using Npgsql;

namespace BookingService;

public static class Schema
{
    // seats_held counts pending and confirmed bookings. A seat is held before the customer is
    // charged, so nobody pays for a seat that does not exist.
    private const string Sql = """
        CREATE TABLE IF NOT EXISTS events (
            id          uuid    PRIMARY KEY,
            name        text    NOT NULL,
            capacity    integer NOT NULL CHECK (capacity >= 0),
            price_cents bigint  NOT NULL CHECK (price_cents > 0),
            seats_held  integer NOT NULL DEFAULT 0,
            CHECK (seats_held >= 0 AND seats_held <= capacity)
        );

        CREATE TABLE IF NOT EXISTS bookings (
            id              uuid        PRIMARY KEY,
            idempotency_key text        NOT NULL UNIQUE,
            event_id        uuid        NOT NULL REFERENCES events (id),
            customer_id     text        NOT NULL,
            amount_cents    bigint      NOT NULL,
            status          text        NOT NULL
                            CHECK (status IN ('pending', 'confirmed', 'declined', 'sold_out')),
            charge_id       text        NULL,
            attempts        integer     NOT NULL DEFAULT 0,
            lease_token     uuid        NULL,
            lease_until     timestamptz NOT NULL DEFAULT now(),
            verify_after    timestamptz NULL,
            created_at      timestamptz NOT NULL DEFAULT now()
        );

        CREATE INDEX IF NOT EXISTS bookings_confirmed ON bookings (event_id) WHERE status = 'confirmed';
        CREATE INDEX IF NOT EXISTS bookings_pending ON bookings (lease_until) WHERE status = 'pending';
        CREATE INDEX IF NOT EXISTS bookings_verify ON bookings (verify_after) WHERE verify_after IS NOT NULL;
        """;

    public static async Task CreateAsync(NpgsqlDataSource db)
    {
        await using var connection = await db.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();

        // Instances that start at the same moment take turns.
        await using (var lockCommand = new NpgsqlCommand("SELECT pg_advisory_xact_lock(727274001)", connection, transaction))
            await lockCommand.ExecuteNonQueryAsync();

        await using (var command = new NpgsqlCommand(Sql, connection, transaction))
            await command.ExecuteNonQueryAsync();

        await transaction.CommitAsync();
    }
}
