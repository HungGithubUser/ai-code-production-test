using Npgsql;

namespace BookingService;

public static class Schema
{
    // seats_taken counts held seats: pending + confirmed bookings.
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
            event_id        uuid        NOT NULL REFERENCES events (id),
            customer_id     text        NOT NULL,
            idempotency_key text        NOT NULL,
            status          text        NOT NULL
                CHECK (status IN ('pending', 'confirmed', 'declined', 'sold_out', 'expired')),
            amount_cents    bigint      NOT NULL,
            charge_id       text        NULL,
            created_at      timestamptz NOT NULL DEFAULT now(),
            last_charge_at  timestamptz NOT NULL DEFAULT now(),
            attempts        integer     NOT NULL DEFAULT 0,
            next_attempt_at timestamptz NOT NULL DEFAULT now(),
            lease_token     uuid        NULL,
            lease_until     timestamptz NOT NULL,
            refund_check_at timestamptz NULL,
            UNIQUE (event_id, customer_id, idempotency_key)
        );

        CREATE INDEX IF NOT EXISTS bookings_pending
            ON bookings (next_attempt_at) WHERE status = 'pending';

        CREATE INDEX IF NOT EXISTS bookings_refund_check
            ON bookings (refund_check_at) WHERE refund_check_at IS NOT NULL;
        """;

    public static async Task CreateAsync(NpgsqlDataSource dataSource)
    {
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();

        // Instances starting together would otherwise race inside CREATE ... IF NOT EXISTS.
        await using (var lockCommand = new NpgsqlCommand("SELECT pg_advisory_xact_lock(727274001)", connection, transaction))
        {
            await lockCommand.ExecuteNonQueryAsync();
        }

        await using (var command = new NpgsqlCommand(Sql, connection, transaction))
        {
            await command.ExecuteNonQueryAsync();
        }

        await transaction.CommitAsync();
    }
}
