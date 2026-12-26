namespace BookingService;

using Dapper;
using Npgsql;

static class EventEndpoints
{
    public static void MapEventEndpoints(this WebApplication app)
    {
        app.MapPost("/events", CreateEvent);
        app.MapGet("/events/{eventId}", GetEvent);
    }

    static async Task<IResult> CreateEvent(CreateEventRequest req, NpgsqlDataSource db)
    {
        if (string.IsNullOrWhiteSpace(req.Name))
            return Results.BadRequest(new { error = "name is required" });
        if (req.Capacity <= 0)
            return Results.BadRequest(new { error = "capacity must be positive" });
        if (req.PriceCents < 0)
            return Results.BadRequest(new { error = "priceCents must be non-negative" });

        await using var conn = await db.OpenConnectionAsync();
        var eventId = await conn.ExecuteScalarAsync<Guid>(
            """
            INSERT INTO events (name, capacity, price_cents)
            VALUES (@Name, @Capacity, @PriceCents)
            RETURNING event_id
            """,
            new { req.Name, req.Capacity, req.PriceCents });

        return Results.Created(
            $"/events/{eventId}",
            new { eventId = eventId.ToString() });
    }

    static async Task<IResult> GetEvent(string eventId, NpgsqlDataSource db)
    {
        if (!Guid.TryParse(eventId, out var id))
            return Results.NotFound();

        await using var conn = await db.OpenConnectionAsync();
        var row = await conn.QueryFirstOrDefaultAsync(
            """
            SELECT event_id, name, capacity, price_cents, seats_booked
            FROM events WHERE event_id = @Id
            """,
            new { Id = id });

        if (row is null) return Results.NotFound();

        return Results.Ok(new
        {
            eventId = ((Guid)row.event_id).ToString(),
            name = (string)row.name,
            capacity = (int)row.capacity,
            priceCents = (int)row.price_cents,
            seatsBooked = (int)row.seats_booked,
        });
    }
}

record CreateEventRequest(string Name, int Capacity, int PriceCents);
