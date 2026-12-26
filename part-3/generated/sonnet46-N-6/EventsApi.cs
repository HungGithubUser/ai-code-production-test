using Dapper;
using Npgsql;

namespace BookingService;

public static class EventsApi
{
    public static async Task<IResult> CreateEvent(
        CreateEventRequest? body,
        NpgsqlDataSource db)
    {
        if (body == null
            || string.IsNullOrWhiteSpace(body.Name)
            || body.Capacity <= 0
            || body.PriceCents < 0)
            return Results.BadRequest(new { error = "invalid_request" });

        await using var conn = await db.OpenConnectionAsync();

        var eventId = await conn.ExecuteScalarAsync<Guid>(
            "INSERT INTO events (name, capacity, price_cents) VALUES (@name, @capacity, @priceCents) RETURNING event_id",
            new { name = body.Name, capacity = body.Capacity, priceCents = body.PriceCents });

        return Results.Created($"/events/{eventId}", new { eventId = eventId.ToString() });
    }

    public static async Task<IResult> GetEvent(
        string eventId,
        NpgsqlDataSource db)
    {
        if (!Guid.TryParse(eventId, out var eventGuid))
            return Results.NotFound();

        await using var conn = await db.OpenConnectionAsync();

        var evt = await conn.QuerySingleOrDefaultAsync<EventRow>(
            "SELECT event_id, name, capacity, price_cents FROM events WHERE event_id = @id",
            new { id = eventGuid });

        if (evt == null)
            return Results.NotFound();

        var seatsBooked = await conn.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM bookings WHERE event_id = @id AND status = 'confirmed'",
            new { id = eventGuid });

        return Results.Ok(new
        {
            eventId = evt.EventId.ToString(),
            name = evt.Name,
            capacity = evt.Capacity,
            priceCents = evt.PriceCents,
            seatsBooked
        });
    }
}
