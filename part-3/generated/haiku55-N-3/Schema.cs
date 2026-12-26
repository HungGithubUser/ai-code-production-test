using Npgsql;

namespace BookingService;

/// <summary>Creates the tables at startup. Safe to run from several instances at once.</summary>
public static class Schema
{
    // Session-level advisory lock: the second instance waits until the first has finished.
    private const long SchemaLock = 727_274_001;

    private static readonly string[] Statements =
    [
        """
        CREATE TABLE IF NOT EXISTS events (
            id           text         PRIMARY KEY,
            name         text         NOT NULL,
            capacity     integer      NOT NULL CHECK (capacity > 0),
            price_cents  integer      NOT NULL CHECK (price_cents > 0),
            created_at   timestamptz  NOT NULL DEFAULT now()
        )
        """,
        """
        CREATE TABLE IF NOT EXISTS bookings (
            id               text         PRIMARY KEY,
            idempotency_key  text         NOT NULL UNIQUE,
            event_id         text         NOT NULL REFERENCES events (id),
            customer_id      text         NOT NULL,
            status           text         NOT NULL
                             CHECK (status IN ('processing', 'confirmed', 'declined', 'sold_out')),
            charge_id        text         NULL,
            created_at       timestamptz  NOT NULL DEFAULT now(),
            updated_at       timestamptz  NOT NULL DEFAULT now()
        )
        """,
        // Seats in use: processing and confirmed bookings. Used when claiming a seat.
        """
        CREATE INDEX IF NOT EXISTS ix_bookings_seats
            ON bookings (event_id)
            WHERE status IN ('processing', 'confirmed')
        """,
        // Bookings still waiting on the payment. Used by the background completion job.
        """
        CREATE INDEX IF NOT EXISTS ix_bookings_processing
            ON bookings (created_at)
            WHERE status = 'processing'
        """,
    ];

    public static async Task EnsureCreatedAsync(NpgsqlDataSource dataSource, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);

        await ExecuteAsync(conn, $"SELECT pg_advisory_lock({SchemaLock})", ct);
        try
        {
            foreach (var sql in Statements)
            {
                await ExecuteAsync(conn, sql, ct);
            }
        }
        finally
        {
            await ExecuteAsync(conn, $"SELECT pg_advisory_unlock({SchemaLock})", ct);
        }
    }

    private static async Task ExecuteAsync(NpgsqlConnection conn, string sql, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand(sql, conn);
        await cmd.ExecuteNonQueryAsync(ct);
    }
}
