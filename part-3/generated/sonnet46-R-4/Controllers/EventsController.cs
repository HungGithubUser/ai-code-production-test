using Dapper;
using Microsoft.AspNetCore.Mvc;
using Npgsql;

namespace BookingService.Controllers;

[ApiController]
public class EventsController : ControllerBase
{
    private readonly NpgsqlDataSource _db;

    public EventsController(NpgsqlDataSource db) => _db = db;

    [HttpPost("/events")]
    public async Task<IActionResult> CreateEvent([FromBody] CreateEventRequest? req)
    {
        if (req is null
            || string.IsNullOrWhiteSpace(req.Name)
            || req.Capacity <= 0
            || req.PriceCents < 0)
        {
            return BadRequest(new { error = "invalid_request" });
        }

        await using var conn = await _db.OpenConnectionAsync();
        var id = await conn.ExecuteScalarAsync<Guid>(
            "INSERT INTO events (name, capacity, price_cents) VALUES (@Name, @Capacity, @PriceCents) RETURNING id",
            new { req.Name, req.Capacity, req.PriceCents });

        return StatusCode(201, new { eventId = id.ToString() });
    }

    [HttpGet("/events/{eventId}")]
    public async Task<IActionResult> GetEvent(string eventId)
    {
        if (!Guid.TryParse(eventId, out var id))
            return NotFound();

        await using var conn = await _db.OpenConnectionAsync();
        var ev = await conn.QuerySingleOrDefaultAsync<EventRow>(
            "SELECT id, name, capacity, price_cents, seats_booked FROM events WHERE id = @Id",
            new { Id = id });

        if (ev is null) return NotFound();

        return Ok(new
        {
            eventId = ev.id.ToString(),
            name = ev.name,
            capacity = ev.capacity,
            priceCents = ev.price_cents,
            seatsBooked = ev.seats_booked
        });
    }
}

public record CreateEventRequest(string? Name, int Capacity, int PriceCents);
