using Npgsql;

public static class EventEndpoints
{
    public static async Task<IResult> Create(CreateEventRequest req, NpgsqlDataSource db)
    {
        if (string.IsNullOrWhiteSpace(req.Name) || req.Capacity <= 0 || req.PriceCents < 0)
            return Results.BadRequest(new { error = "invalid_request" });

        await using var conn = await db.OpenConnectionAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO events (name, capacity, price_cents)
            VALUES (@name, @capacity, @priceCents)
            RETURNING event_id
            """;
        cmd.Parameters.AddWithValue("name", req.Name);
        cmd.Parameters.AddWithValue("capacity", req.Capacity);
        cmd.Parameters.AddWithValue("priceCents", req.PriceCents);

        var id = (Guid)(await cmd.ExecuteScalarAsync())!;
        return Results.Created($"/events/{id}", new { eventId = id.ToString() });
    }

    public static async Task<IResult> GetById(string eventId, NpgsqlDataSource db)
    {
        if (!Guid.TryParse(eventId, out var id))
            return Results.NotFound();

        await using var conn = await db.OpenConnectionAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT e.event_id, e.name, e.capacity, e.price_cents,
                   COUNT(b.booking_id) FILTER (WHERE b.status = 'confirmed') AS seats_booked
            FROM events e
            LEFT JOIN bookings b ON b.event_id = e.event_id
            WHERE e.event_id = @id
            GROUP BY e.event_id, e.name, e.capacity, e.price_cents
            """;
        cmd.Parameters.AddWithValue("id", id);

        await using var reader = await cmd.ExecuteReaderAsync();
        if (!await reader.ReadAsync())
            return Results.NotFound();

        return Results.Ok(new
        {
            eventId = reader.GetGuid(0).ToString(),
            name = reader.GetString(1),
            capacity = reader.GetInt32(2),
            priceCents = reader.GetInt32(3),
            seatsBooked = reader.GetInt64(4)
        });
    }
}

public record CreateEventRequest(string Name, int Capacity, int PriceCents);
