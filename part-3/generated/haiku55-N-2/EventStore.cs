using Npgsql;

public sealed class EventStore(NpgsqlDataSource dataSource)
{
    public async Task<Guid> CreateAsync(string name, int capacity, int priceCents, CancellationToken ct)
    {
        var eventId = Guid.NewGuid();

        await using var cmd = dataSource.CreateCommand(
            "INSERT INTO events (event_id, name, capacity, price_cents) VALUES (@eventId, @name, @capacity, @priceCents)");
        cmd.Parameters.AddWithValue("eventId", eventId);
        cmd.Parameters.AddWithValue("name", name);
        cmd.Parameters.AddWithValue("capacity", capacity);
        cmd.Parameters.AddWithValue("priceCents", priceCents);
        await cmd.ExecuteNonQueryAsync(ct);

        return eventId;
    }

    public async Task<EventResponse?> GetAsync(Guid eventId, CancellationToken ct)
    {
        await using var cmd = dataSource.CreateCommand("""
            SELECT e.name,
                   e.capacity,
                   e.price_cents,
                   (SELECT count(*) FROM bookings b
                     WHERE b.event_id = e.event_id AND b.status = 'confirmed') AS seats_booked
            FROM events e
            WHERE e.event_id = @eventId
            """);
        cmd.Parameters.AddWithValue("eventId", eventId);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
        {
            return null;
        }

        return new EventResponse(
            eventId.ToString(),
            reader.GetString(0),
            reader.GetInt32(1),
            reader.GetInt32(2),
            (int)reader.GetInt64(3));
    }
}
