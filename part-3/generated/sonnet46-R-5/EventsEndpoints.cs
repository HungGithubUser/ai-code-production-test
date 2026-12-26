namespace BookingService;

using Npgsql;

static class EventsEndpoints
{
    public static async Task<IResult> CreateEvent(
        CreateEventRequest body,
        NpgsqlDataSource db,
        CancellationToken ct)
    {
        var id = Guid.NewGuid();
        await using var conn = await db.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand(
            "INSERT INTO events (id, name, capacity, price_cents) VALUES ($1, $2, $3, $4)", conn);
        cmd.Parameters.AddWithValue(id);
        cmd.Parameters.AddWithValue(body.Name);
        cmd.Parameters.AddWithValue(body.Capacity);
        cmd.Parameters.AddWithValue(body.PriceCents);
        await cmd.ExecuteNonQueryAsync(ct);
        return Results.Created($"/events/{id}", new { eventId = id.ToString() });
    }

    public static async Task<IResult> GetEvent(
        string eventId,
        NpgsqlDataSource db,
        CancellationToken ct)
    {
        if (!Guid.TryParse(eventId, out var guid))
            return Results.NotFound();

        await using var conn = await db.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand("""
            SELECT e.id, e.name, e.capacity, e.price_cents,
                   COUNT(b.id) FILTER (WHERE b.status = 'confirmed') AS seats_booked
            FROM events e
            LEFT JOIN bookings b ON b.event_id = e.id
            WHERE e.id = $1
            GROUP BY e.id, e.name, e.capacity, e.price_cents
            """, conn);
        cmd.Parameters.AddWithValue(guid);
        await using var reader = await cmd.ExecuteReaderAsync(ct);

        if (!await reader.ReadAsync(ct))
            return Results.NotFound();

        return Results.Ok(new
        {
            eventId    = reader.GetGuid(0).ToString(),
            name       = reader.GetString(1),
            capacity   = reader.GetInt32(2),
            priceCents = reader.GetInt32(3),
            seatsBooked = (int)reader.GetInt64(4),
        });
    }
}

record CreateEventRequest(string Name, int Capacity, int PriceCents);
