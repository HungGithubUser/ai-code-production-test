using Npgsql;

namespace BookingService.Data;

public sealed record EventView(Guid Id, string Name, int Capacity, int PriceCents, int SeatsBooked);

public sealed class EventRepository(NpgsqlDataSource db)
{
    public async Task<Guid> CreateAsync(string name, int capacity, int priceCents)
    {
        var id = Guid.NewGuid();

        await using var conn = await db.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(
            "INSERT INTO events (id, name, capacity, price_cents) VALUES (@id, @name, @capacity, @price)", conn);
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("name", name);
        cmd.Parameters.AddWithValue("capacity", capacity);
        cmd.Parameters.AddWithValue("price", priceCents);
        await cmd.ExecuteNonQueryAsync();

        return id;
    }

    public async Task<EventView?> GetAsync(Guid id)
    {
        await using var conn = await db.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand("""
            SELECT e.id, e.name, e.capacity, e.price_cents,
                   (SELECT count(*)::int FROM bookings b
                     WHERE b.event_id = e.id AND b.status = 'confirmed') AS seats_booked
              FROM events e
             WHERE e.id = @id
            """, conn);
        cmd.Parameters.AddWithValue("id", id);

        await using var reader = await cmd.ExecuteReaderAsync();
        if (!await reader.ReadAsync())
            return null;

        return new EventView(
            reader.GetGuid(0),
            reader.GetString(1),
            reader.GetInt32(2),
            reader.GetInt32(3),
            reader.GetInt32(4));
    }
}
