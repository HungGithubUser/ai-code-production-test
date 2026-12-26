namespace BookingService;

using Dapper;
using Npgsql;

internal static class EventEndpoints
{
    internal static void Map(WebApplication app)
    {
        app.MapPost("/events", Create);
        app.MapGet("/events/{eventId}", GetById);
    }

    private static async Task<IResult> Create(
        CreateEventRequest?  body,
        NpgsqlDataSource     db,
        CancellationToken    ct)
    {
        if (body is null
            || string.IsNullOrWhiteSpace(body.Name)
            || body.Capacity <= 0
            || body.PriceCents < 0)
        {
            return Results.BadRequest(new ErrorResponse("invalid request body"));
        }

        await using var conn = await db.OpenConnectionAsync(ct);

        var eventId = await conn.ExecuteScalarAsync<Guid>(
            """
            INSERT INTO events (name, capacity, price_cents)
            VALUES (@name, @capacity, @priceCents)
            RETURNING event_id
            """,
            new { name = body.Name, capacity = body.Capacity, priceCents = body.PriceCents });

        return Results.Json(new CreateEventResponse(eventId.ToString()), statusCode: 201);
    }

    private static async Task<IResult> GetById(
        string           eventId,
        NpgsqlDataSource db,
        CancellationToken ct)
    {
        if (!Guid.TryParse(eventId, out var guid))
            return Results.NotFound();

        await using var conn = await db.OpenConnectionAsync(ct);

        var evt = await conn.QueryFirstOrDefaultAsync<DbEvent>(
            """
            SELECT event_id  AS EventId,
                   name      AS Name,
                   capacity  AS Capacity,
                   price_cents AS PriceCents
            FROM events
            WHERE event_id = @id
            """,
            new { id = guid });

        if (evt is null) return Results.NotFound();

        var seatsBooked = await conn.ExecuteScalarAsync<int>(
            """
            SELECT COUNT(*)
            FROM bookings
            WHERE event_id = @id AND status = 'confirmed'
            """,
            new { id = guid });

        return Results.Ok(new GetEventResponse(
            evt.EventId.ToString(),
            evt.Name,
            evt.Capacity,
            evt.PriceCents,
            seatsBooked));
    }
}
