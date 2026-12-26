using Dapper;
using Npgsql;

namespace BookingService;

static class EventsEndpoints
{
    public static async Task<IResult> CreateEvent(CreateEventRequest req, NpgsqlDataSource db)
    {
        if (string.IsNullOrWhiteSpace(req.Name) || req.Capacity <= 0 || req.PriceCents < 0)
            return Results.BadRequest();

        await using var conn = await db.OpenConnectionAsync();
        var id = await conn.ExecuteScalarAsync<Guid>(
            "INSERT INTO events (name, capacity, price_cents) VALUES (@Name, @Capacity, @PriceCents) RETURNING id",
            new { req.Name, req.Capacity, req.PriceCents });

        return Results.Created($"/events/{id}", new { eventId = id.ToString() });
    }

    public static async Task<IResult> GetEvent(string eventId, NpgsqlDataSource db)
    {
        if (!Guid.TryParse(eventId, out var id))
            return Results.NotFound();

        await using var conn = await db.OpenConnectionAsync();
        var evt = await conn.QuerySingleOrDefaultAsync<EventWithSeats>(
            """
            SELECT e.id          AS Id,
                   e.name        AS Name,
                   e.capacity    AS Capacity,
                   e.price_cents AS PriceCents,
                   COUNT(b.id) FILTER (WHERE b.status = 'confirmed') AS SeatsBooked
            FROM events e
            LEFT JOIN bookings b ON b.event_id = e.id
            WHERE e.id = @id
            GROUP BY e.id, e.name, e.capacity, e.price_cents
            """,
            new { id });

        if (evt is null)
            return Results.NotFound();

        return Results.Ok(new
        {
            eventId    = evt.Id.ToString(),
            name       = evt.Name,
            capacity   = evt.Capacity,
            priceCents = evt.PriceCents,
            seatsBooked = evt.SeatsBooked
        });
    }
}
