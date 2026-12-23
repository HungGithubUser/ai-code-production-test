using Npgsql;

namespace BookingService;

public static class Database
{
    // seats_taken counts confirmed AND pending bookings, so a seat is held while it is being paid for.
    // The CHECK on it is the last line of defence against overselling.
    private const string Schema = """
        CREATE TABLE IF NOT EXISTS events (
            id          uuid    PRIMARY KEY,
            name        text    NOT NULL,
            capacity    integer NOT NULL CHECK (capacity >= 0),
            price_cents integer NOT NULL CHECK (price_cents >= 0),
            seats_taken integer NOT NULL DEFAULT 0,
            CHECK (seats_taken >= 0 AND seats_taken <= capacity)
        );

        CREATE TABLE IF NOT EXISTS bookings (
            id              uuid        PRIMARY KEY,
            event_id        uuid        NOT NULL REFERENCES events (id),
            customer_id     text        NOT NULL,
            idempotency_key text        NOT NULL,
            amount_cents    integer     NOT NULL,
            status          text        NOT NULL CHECK (status IN ('pending', 'confirmed', 'declined', 'sold_out')),
            charge_id       text        NULL,
            attempts        integer     NOT NULL DEFAULT 0,
            lease_until     timestamptz NOT NULL DEFAULT now(),
            next_attempt_at timestamptz NOT NULL DEFAULT now(),
            created_at      timestamptz NOT NULL DEFAULT now(),
            updated_at      timestamptz NOT NULL DEFAULT now(),
            UNIQUE (event_id, customer_id, idempotency_key)
        );

        CREATE INDEX IF NOT EXISTS bookings_confirmed ON bookings (event_id) WHERE status = 'confirmed';
        CREATE INDEX IF NOT EXISTS bookings_pending ON bookings (next_attempt_at) WHERE status = 'pending';
        """;

    public static async Task InitializeAsync(NpgsqlDataSource dataSource)
    {
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();

        // Instances that start together take turns; IF NOT EXISTS alone is not safe against that.
        await using (var lockCommand = new NpgsqlCommand("SELECT pg_advisory_xact_lock(727001)", connection, transaction))
        {
            await lockCommand.ExecuteNonQueryAsync();
        }

        await using (var schemaCommand = new NpgsqlCommand(Schema, connection, transaction))
        {
            await schemaCommand.ExecuteNonQueryAsync();
        }

        await transaction.CommitAsync();
    }
}
