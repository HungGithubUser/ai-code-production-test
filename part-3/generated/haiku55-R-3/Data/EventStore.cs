using BookingService.Api;
using Npgsql;

namespace BookingService.Data;

public sealed class EventStore(NpgsqlDataSource db)
{
    public async Task<Guid> CreateAsync(string name, int capacity, int priceCents, CancellationToken ct)
    {
        var id = Guid.NewGuid();

        await using var conn = await db.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand(
            "INSERT INTO events (event_id, name, capacity, price_cents) VALUES (@id, @name, @capacity, @price)", conn);
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("name", name);
        cmd.Parameters.AddWithValue("capacity", capacity);
        cmd.Parameters.AddWithValue("price", priceCents);
        await cmd.ExecuteNonQueryAsync(ct);

        return id;
    }

    public async Task<EventView?> GetAsync(Guid id, CancellationToken ct)
    {
        await using var conn = await db.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand("""
            SELECT e.name,
                   e.capacity,
                   e.price_cents,
                   (SELECT count(*)::int FROM bookings b
                     WHERE b.event_id = e.event_id AND b.status = 'confirmed') AS seats_booked
              FROM events e
             WHERE e.event_id = @id
            """, conn);
        cmd.Parameters.AddWithValue("id", id);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
            return null;

        return new EventView(
            id.ToString("D"),
            reader.GetString(0),
            reader.GetInt32(1),
            reader.GetInt32(2),
            reader.GetInt32(3));
    }
}
