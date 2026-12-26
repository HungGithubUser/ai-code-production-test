using BookingService.Contracts;
using Npgsql;

namespace BookingService.Events;

public sealed class EventStore(NpgsqlDataSource dataSource)
{
    public async Task<Guid> CreateAsync(string name, int capacity, int priceCents, CancellationToken ct)
    {
        var eventId = Guid.NewGuid();

        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand(
            "INSERT INTO events (id, name, capacity, price_cents) VALUES (@id, @name, @capacity, @price_cents)",
            conn);
        cmd.Parameters.AddWithValue("id", eventId);
        cmd.Parameters.AddWithValue("name", name);
        cmd.Parameters.AddWithValue("capacity", capacity);
        cmd.Parameters.AddWithValue("price_cents", priceCents);
        await cmd.ExecuteNonQueryAsync(ct);

        return eventId;
    }

    public async Task<EventResponse?> GetAsync(Guid eventId, CancellationToken ct)
    {
        const string sql = """
            SELECT e.id, e.name, e.capacity, e.price_cents,
                   (SELECT count(*) FROM bookings b WHERE b.event_id = e.id AND b.status = 'confirmed')
            FROM events e
            WHERE e.id = @id
            """;

        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("id", eventId);
        await using var reader = await cmd.ExecuteReaderAsync(ct);

        if (!await reader.ReadAsync(ct))
        {
            return null;
        }

        return new EventResponse(
            reader.GetGuid(0),
            reader.GetString(1),
            reader.GetInt32(2),
            reader.GetInt32(3),
            (int)reader.GetInt64(4));
    }
}
