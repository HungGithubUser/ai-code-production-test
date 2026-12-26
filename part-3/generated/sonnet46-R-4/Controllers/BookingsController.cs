using System.Text.Json;
using Dapper;
using Microsoft.AspNetCore.Mvc;
using Npgsql;

namespace BookingService.Controllers;

[ApiController]
public class BookingsController : ControllerBase
{
    private readonly NpgsqlDataSource _db;
    private readonly PaymentClient _payments;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public BookingsController(NpgsqlDataSource db, PaymentClient payments)
    {
        _db = db;
        _payments = payments;
    }

    [HttpPost("/events/{eventId}/bookings")]
    public async Task<IActionResult> CreateBooking(
        string eventId,
        [FromBody] CreateBookingRequest? req,
        CancellationToken ct)
    {
        if (!Request.Headers.TryGetValue("Idempotency-Key", out var keyValues)
            || string.IsNullOrWhiteSpace(keyValues.ToString()))
        {
            return BadRequest(new { error = "missing_idempotency_key" });
        }

        var idempotencyKey = keyValues.ToString();

        if (req is null || string.IsNullOrWhiteSpace(req.CustomerId))
            return BadRequest(new { error = "missing_customer_id" });

        if (!Guid.TryParse(eventId, out var eventGuid))
            return NotFound();

        var customerId = req.CustomerId;

        await using var conn = await _db.OpenConnectionAsync(ct);

        // --- Check for a completed idempotency entry ---
        var iKey = await conn.QuerySingleOrDefaultAsync<IdempotencyKeyRow>(
            "SELECT key, booking_id, http_status, response_json, created_at FROM idempotency_keys WHERE key = @Key",
            new { Key = idempotencyKey });

        if (iKey?.http_status is not null)
        {
            // Return the cached terminal response.
            var cachedBody = iKey.response_json is not null
                ? (object)JsonSerializer.Deserialize<JsonElement>(iKey.response_json)
                : null;
            return StatusCode(iKey.http_status.Value, cachedBody);
        }

        // --- Claim or recover the idempotency key ---
        Guid bookingId;

        if (iKey is null)
        {
            // Try to be the first to claim this key.
            bookingId = Guid.NewGuid();
            var inserted = await conn.ExecuteAsync(
                "INSERT INTO idempotency_keys (key, booking_id) VALUES (@Key, @BookingId) ON CONFLICT DO NOTHING",
                new { Key = idempotencyKey, BookingId = bookingId });

            if (inserted == 0)
            {
                // Another instance claimed it between our SELECT and INSERT.
                return StatusCode(503, new { error = "concurrent_request" });
            }
        }
        else
        {
            // Row exists but no terminal status — the previous attempt is in progress or crashed.
            bookingId = iKey.booking_id;
            var age = DateTime.UtcNow - DateTime.SpecifyKind(iKey.created_at, DateTimeKind.Utc);

            if (age < TimeSpan.FromSeconds(60))
            {
                // Still within the window — concurrent request; let the first one finish.
                return StatusCode(503, new { error = "concurrent_request" });
            }

            // --- Crash recovery: the original worker likely died ---

            // Check if the booking was already confirmed in DB.
            var existingBooking = await conn.QuerySingleOrDefaultAsync<BookingRow>(
                "SELECT id, event_id, customer_id, status, charge_id FROM bookings WHERE id = @Id",
                new { Id = bookingId });

            if (existingBooking?.status == "confirmed")
            {
                return await FinalizeIdempotencyAndReturn201(conn, idempotencyKey, bookingId,
                    existingBooking.event_id, existingBooking.customer_id);
            }

            // Check the payment provider for a succeeded charge using booking_id as reference.
            var recoveredChargeId = await _payments.FindSucceededChargeIdAsync(bookingId.ToString(), ct);
            if (recoveredChargeId is not null)
            {
                // Payment succeeded but we crashed before confirming the booking.
                await conn.ExecuteAsync(
                    "UPDATE bookings SET status = 'confirmed', charge_id = @ChargeId WHERE id = @Id",
                    new { ChargeId = recoveredChargeId, Id = bookingId });

                return await FinalizeIdempotencyAndReturn201(conn, idempotencyKey, bookingId,
                    eventGuid, customerId);
            }

            // Cannot recover; return 503 so the client retries later.
            return StatusCode(503, new { error = "processing_failed" });
        }

        // --- We own the idempotency key; process the booking ---

        // Reserve a seat atomically inside a transaction.
        await using (var tx = await conn.BeginTransactionAsync(ct))
        {
            var ev = await conn.QuerySingleOrDefaultAsync<EventRow>(
                "SELECT id, capacity, price_cents, seats_booked FROM events WHERE id = @Id FOR UPDATE",
                new { Id = eventGuid }, tx);

            if (ev is null)
            {
                await tx.RollbackAsync(ct);
                // Clean up the idempotency key so the event-not-found 404 isn't cached
                // (the event might be created later; it's not a terminal business outcome).
                await conn.ExecuteAsync(
                    "DELETE FROM idempotency_keys WHERE key = @Key",
                    new { Key = idempotencyKey });
                return NotFound();
            }

            if (ev.seats_booked >= ev.capacity)
            {
                await tx.RollbackAsync(ct);
                var soldOutJson = JsonSerializer.Serialize(new { error = "sold_out" }, JsonOpts);
                await conn.ExecuteAsync(
                    "UPDATE idempotency_keys SET http_status = 409, response_json = @Json WHERE key = @Key",
                    new { Json = soldOutJson, Key = idempotencyKey });
                return StatusCode(409, new { error = "sold_out" });
            }

            await conn.ExecuteAsync(
                "UPDATE events SET seats_booked = seats_booked + 1 WHERE id = @Id",
                new { Id = eventGuid }, tx);

            await conn.ExecuteAsync(
                "INSERT INTO bookings (id, event_id, customer_id, status) VALUES (@Id, @EventId, @CustomerId, 'pending')",
                new { Id = bookingId, EventId = eventGuid, CustomerId = customerId }, tx);

            await tx.CommitAsync(ct);

            // Seat is reserved and booking is in 'pending'. Call payment outside the transaction.
            var priceCents = ev.price_cents;

            var charge = await _payments.ChargeAsync(
                customerId, priceCents, bookingId.ToString(), idempotencyKey, ct);

            if (charge.Outcome == ChargeOutcome.Succeeded)
            {
                await using var tx2 = await conn.BeginTransactionAsync(ct);
                await conn.ExecuteAsync(
                    "UPDATE bookings SET status = 'confirmed', charge_id = @ChargeId WHERE id = @Id",
                    new { ChargeId = charge.ChargeId, Id = bookingId }, tx2);

                var successResponse = BuildConfirmedResponse(bookingId, eventGuid, customerId);
                var successJson = JsonSerializer.Serialize(successResponse, JsonOpts);
                await conn.ExecuteAsync(
                    "UPDATE idempotency_keys SET http_status = 201, response_json = @Json WHERE key = @Key",
                    new { Json = successJson, Key = idempotencyKey }, tx2);

                await tx2.CommitAsync(ct);
                return StatusCode(201, successResponse);
            }

            if (charge.Outcome == ChargeOutcome.Declined)
            {
                await using var tx3 = await conn.BeginTransactionAsync(ct);
                await conn.ExecuteAsync(
                    "UPDATE events SET seats_booked = seats_booked - 1 WHERE id = @Id",
                    new { Id = eventGuid }, tx3);
                await conn.ExecuteAsync(
                    "UPDATE bookings SET status = 'failed' WHERE id = @Id",
                    new { Id = bookingId }, tx3);

                var declinedJson = JsonSerializer.Serialize(new { error = "payment_declined" }, JsonOpts);
                await conn.ExecuteAsync(
                    "UPDATE idempotency_keys SET http_status = 402, response_json = @Json WHERE key = @Key",
                    new { Json = declinedJson, Key = idempotencyKey }, tx3);

                await tx3.CommitAsync(ct);
                return StatusCode(402, new { error = "payment_declined" });
            }

            // Payment call errored — check if the charge actually went through.
            var fallbackChargeId = await _payments.FindSucceededChargeIdAsync(bookingId.ToString(), ct);
            if (fallbackChargeId is not null)
            {
                await using var tx4 = await conn.BeginTransactionAsync(ct);
                await conn.ExecuteAsync(
                    "UPDATE bookings SET status = 'confirmed', charge_id = @ChargeId WHERE id = @Id",
                    new { ChargeId = fallbackChargeId, Id = bookingId }, tx4);

                var recResponse = BuildConfirmedResponse(bookingId, eventGuid, customerId);
                var recJson = JsonSerializer.Serialize(recResponse, JsonOpts);
                await conn.ExecuteAsync(
                    "UPDATE idempotency_keys SET http_status = 201, response_json = @Json WHERE key = @Key",
                    new { Json = recJson, Key = idempotencyKey }, tx4);

                await tx4.CommitAsync(ct);
                return StatusCode(201, recResponse);
            }

            // Charge did not succeed. Unreserve the seat and clean up so the client can retry.
            try
            {
                await using var txClean = await conn.BeginTransactionAsync();
                await conn.ExecuteAsync(
                    "UPDATE events SET seats_booked = seats_booked - 1 WHERE id = @Id",
                    new { Id = eventGuid }, txClean);
                await conn.ExecuteAsync(
                    "UPDATE bookings SET status = 'failed' WHERE id = @Id",
                    new { Id = bookingId }, txClean);
                // Delete idempotency key so the client's next retry is treated as a fresh attempt.
                await conn.ExecuteAsync(
                    "DELETE FROM idempotency_keys WHERE key = @Key",
                    new { Key = idempotencyKey }, txClean);
                await txClean.CommitAsync();
            }
            catch
            {
                // Best-effort cleanup; the 60 s recovery window will handle it on retry.
            }

            return StatusCode(500, new { error = "payment_error" });
        }
    }

    private static object BuildConfirmedResponse(Guid bookingId, Guid eventId, string customerId) =>
        new
        {
            bookingId = bookingId.ToString(),
            eventId = eventId.ToString(),
            customerId,
            status = "confirmed"
        };

    private async Task<IActionResult> FinalizeIdempotencyAndReturn201(
        Npgsql.NpgsqlConnection conn,
        string idempotencyKey,
        Guid bookingId,
        Guid eventId,
        string customerId)
    {
        var response = BuildConfirmedResponse(bookingId, eventId, customerId);
        var json = JsonSerializer.Serialize(response, JsonOpts);
        await conn.ExecuteAsync(
            "UPDATE idempotency_keys SET http_status = 201, response_json = @Json WHERE key = @Key",
            new { Json = json, Key = idempotencyKey });
        return StatusCode(201, response);
    }
}

public record CreateBookingRequest(string? CustomerId);
