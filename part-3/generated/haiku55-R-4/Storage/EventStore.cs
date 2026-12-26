using Npgsql;

namespace BookingService.Storage;

public sealed class EventStore(NpgsqlDataSource db)
{
    public async Task<string> CreateAsync(string name, int capacity, long priceCents, CancellationToken ct)
    {
        var eventId = Guid.NewGuid().ToString("N");

        await using var cmd = db.CreateCommand(
            "INSERT INTO events (event_id, name, capacity, price_cents) VALUES (@id, @name, @capacity, @price)");
        cmd.Parameters.AddWithValue("id", eventId);
        cmd.Parameters.AddWithValue("name", name);
        cmd.Parameters.AddWithValue("capacity", capacity);
        cmd.Parameters.AddWithValue("price", priceCents);
        await cmd.ExecuteNonQueryAsync(ct);

        return eventId;
    }

    public async Task<EventView?> GetAsync(string eventId, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand("""
            SELECT e.event_id, e.name, e.capacity, e.price_cents,
                   (SELECT count(*)::int FROM booking_requests b
                     WHERE b.event_id = e.event_id AND b.status = 'confirmed') AS seats_booked
            FROM events e
            WHERE e.event_id = @id
            """);
        cmd.Parameters.AddWithValue("id", eventId);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
            return null;

        return new EventView(
            reader.GetString(0),
            reader.GetString(1),
            reader.GetInt32(2),
            reader.GetInt64(3),
            reader.GetInt32(4));
    }
}
