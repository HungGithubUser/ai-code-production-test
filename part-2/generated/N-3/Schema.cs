using Npgsql;

namespace BookingService;

public static class Schema
{
    // events.seats_held counts seats taken by confirmed AND pending bookings. A seat is held before
    // the customer is charged, so a successful charge always has a seat waiting for it.
    //
    // The advisory lock stops two instances that start together from creating the tables at once.
    private const string Sql = """
        SELECT pg_advisory_xact_lock(727274001);

        CREATE TABLE IF NOT EXISTS events (
            id          uuid    PRIMARY KEY,
            name        text    NOT NULL,
            capacity    integer NOT NULL CHECK (capacity >= 0),
            price_cents bigint  NOT NULL CHECK (price_cents > 0),
            seats_held  integer NOT NULL DEFAULT 0 CHECK (seats_held >= 0 AND seats_held <= capacity)
        );

        CREATE TABLE IF NOT EXISTS bookings (
            id                uuid        PRIMARY KEY,
            idempotency_key   text        NOT NULL UNIQUE,
            event_id          uuid        NULL,
            customer_id       text        NOT NULL,
            amount_cents      bigint      NOT NULL DEFAULT 0,
            status            text        NOT NULL
                CHECK (status IN ('pending', 'confirmed', 'declined', 'sold_out', 'event_not_found')),
            attempts          integer     NOT NULL DEFAULT 0,
            lease_token       uuid        NULL,
            lease_until       timestamptz NULL,
            next_reconcile_at timestamptz NOT NULL,
            refund_check_at   timestamptz NULL
        );

        CREATE INDEX IF NOT EXISTS bookings_confirmed ON bookings (event_id) WHERE status = 'confirmed';
        CREATE INDEX IF NOT EXISTS bookings_pending ON bookings (next_reconcile_at) WHERE status = 'pending';
        CREATE INDEX IF NOT EXISTS bookings_refund_check ON bookings (refund_check_at) WHERE refund_check_at IS NOT NULL;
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
