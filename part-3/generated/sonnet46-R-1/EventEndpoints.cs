using Dapper;
using Npgsql;

namespace BookingService;

static class EventEndpoints
{
    public static async Task<IResult> CreateEvent(
        CreateEventRequest body,
        NpgsqlDataSource db)
    {
        await using var conn = await db.OpenConnectionAsync();
        var eventId = await conn.ExecuteScalarAsync<Guid>(
            """
            INSERT INTO events (name, capacity, price_cents)
            VALUES (@Name, @Capacity, @PriceCents)
            RETURNING event_id
            """,
            new { body.Name, body.Capacity, body.PriceCents });

        return Results.Created($"/events/{eventId}", new { eventId = eventId.ToString() });
    }

    public static async Task<IResult> GetEvent(string eventId, NpgsqlDataSource db)
    {
        if (!Guid.TryParse(eventId, out var id))
            return Results.NotFound();

        await using var conn = await db.OpenConnectionAsync();
        var row = await conn.QuerySingleOrDefaultAsync<EventRow>(
            """
            SELECT e.event_id,
                   e.name,
                   e.capacity,
                   e.price_cents,
                   COUNT(b.booking_id) FILTER (WHERE b.status = 'confirmed') AS seats_booked
            FROM events e
            LEFT JOIN bookings b ON b.event_id = e.event_id
            WHERE e.event_id = @Id
            GROUP BY e.event_id, e.name, e.capacity, e.price_cents
            """,
            new { Id = id });

        if (row is null)
            return Results.NotFound();

        return Results.Ok(new
        {
            eventId    = row.EventId.ToString(),
            name       = row.Name,
            capacity   = row.Capacity,
            priceCents = row.PriceCents,
            seatsBooked = row.SeatsBooked
        });
    }
}

record CreateEventRequest(string Name, int Capacity, int PriceCents);

class EventRow
{
    public Guid   EventId     { get; init; }
    public string Name        { get; init; } = "";
    public int    Capacity    { get; init; }
    public int    PriceCents  { get; init; }
    public int    SeatsBooked { get; init; }
}
