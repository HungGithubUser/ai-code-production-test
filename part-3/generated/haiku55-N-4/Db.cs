using Npgsql;

namespace BookingService;

/// Creates the schema at startup. Safe to run from both instances at once.
public static class Db
{
    // Session-level advisory lock: the second instance waits until the first has finished the DDL.
    private const long SchemaLockKey = 727274;

    // Booking status meanings:
    //   pending        - seat held, payment not yet settled. Counts against capacity.
    //   confirmed      - paid and booked. Counts against capacity.
    //   declined       - provider declined the charge. Terminal, no seat.
    //   sold_out       - no seat was free when the key was first seen. Terminal, no seat.
    //   expired        - hold released because no charge exists. Can be re-held by a retry with the same key.
    //   refund_pending - charged but there is no seat. The reconciler refunds it.
    //   refunded       - charge refunded, no booking.
    private const string Schema = @"
CREATE TABLE IF NOT EXISTS events (
    id          text PRIMARY KEY,
    name        text NOT NULL,
    capacity    integer NOT NULL CHECK (capacity > 0),
    price_cents integer NOT NULL CHECK (price_cents >= 0),
    created_at  timestamptz NOT NULL DEFAULT now()
);

CREATE TABLE IF NOT EXISTS bookings (
    id              text PRIMARY KEY,
    event_id        text NOT NULL REFERENCES events (id),
    customer_id     text NOT NULL,
    idempotency_key text NOT NULL UNIQUE,
    status          text NOT NULL CHECK (status IN ('pending', 'confirmed', 'declined', 'sold_out', 'expired', 'refund_pending', 'refunded')),
    charge_id       text NULL,
    created_at      timestamptz NOT NULL DEFAULT now(),
    updated_at      timestamptz NOT NULL DEFAULT now()
);

CREATE INDEX IF NOT EXISTS ix_bookings_event_status ON bookings (event_id, status);
CREATE INDEX IF NOT EXISTS ix_bookings_status_updated ON bookings (status, updated_at);
";

    public static async Task InitializeAsync(NpgsqlDataSource dataSource, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await Sql.ExecAsync(conn, null, "SELECT pg_advisory_lock(@key)", ct, ("key", SchemaLockKey));
        try
        {
            await Sql.ExecAsync(conn, null, Schema, ct);
        }
        finally
        {
            await Sql.ExecAsync(conn, null, "SELECT pg_advisory_unlock(@key)", ct, ("key", SchemaLockKey));
        }
    }
}
