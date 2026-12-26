using System.Data;
using System.Text.Json;
using Dapper;
using Npgsql;

namespace BookingService;

public static class BookingsApi
{
    public static async Task<IResult> CreateBooking(
        string eventId,
        HttpRequest request,
        NpgsqlDataSource db,
        PaymentClient payments)
    {
        if (!request.Headers.TryGetValue("Idempotency-Key", out var ikValues)
            || string.IsNullOrWhiteSpace(ikValues.ToString()))
            return Results.BadRequest(new { error = "missing_idempotency_key" });

        var idempotencyKey = ikValues.ToString();

        if (!Guid.TryParse(eventId, out var eventGuid))
            return Results.NotFound();

        BookingRequest? body;
        try { body = await request.ReadFromJsonAsync<BookingRequest>(); }
        catch { return Results.BadRequest(new { error = "invalid_body" }); }

        if (body == null || string.IsNullOrEmpty(body.CustomerId))
            return Results.BadRequest(new { error = "missing_customer_id" });

        await using var conn = await db.OpenConnectionAsync();

        // Check for existing idempotency key before taking any locks
        var existingIk = await conn.QuerySingleOrDefaultAsync<IdempotencyKeyRow>(
            @"SELECT idempotency_key, event_id, booking_id, status, response_status, response_body
              FROM idempotency_keys WHERE idempotency_key = @key",
            new { key = idempotencyKey });

        if (existingIk != null)
        {
            if (existingIk.Status == "done")
                return CachedResponse(existingIk);

            return await RecoverAsync(existingIk, conn, payments);
        }

        // Begin transaction; lock event row to serialize seat allocation
        await using var tx = await conn.BeginTransactionAsync(IsolationLevel.ReadCommitted);

        var evt = await conn.QuerySingleOrDefaultAsync<EventRow>(
            "SELECT event_id, name, capacity, price_cents FROM events WHERE event_id = @id FOR UPDATE",
            new { id = eventGuid }, tx);

        if (evt == null)
        {
            await tx.RollbackAsync();
            return Results.NotFound();
        }

        // Try to claim idempotency key (another instance may have inserted it concurrently)
        var claimed = await conn.ExecuteAsync(
            @"INSERT INTO idempotency_keys (idempotency_key, event_id, status)
              VALUES (@key, @eid, 'processing')
              ON CONFLICT (idempotency_key) DO NOTHING",
            new { key = idempotencyKey, eid = eventGuid }, tx);

        if (claimed == 0)
        {
            // Another instance claimed this key; read and return its result
            var raceIk = await conn.QuerySingleOrDefaultAsync<IdempotencyKeyRow>(
                @"SELECT idempotency_key, event_id, booking_id, status, response_status, response_body
                  FROM idempotency_keys WHERE idempotency_key = @key",
                new { key = idempotencyKey }, tx);
            await tx.CommitAsync();

            if (raceIk == null) return Results.StatusCode(500);
            if (raceIk.Status == "done") return CachedResponse(raceIk);
            return await RecoverAsync(raceIk, conn, payments);
        }

        // Count seats occupied by pending or confirmed bookings
        var taken = await conn.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM bookings WHERE event_id = @id AND status IN ('pending', 'confirmed')",
            new { id = eventGuid }, tx);

        if (taken >= evt.Capacity)
        {
            const string soldOutBody = """{"error":"sold_out"}""";
            await conn.ExecuteAsync(
                @"UPDATE idempotency_keys
                  SET status = 'done', response_status = 409, response_body = @body
                  WHERE idempotency_key = @key",
                new { body = soldOutBody, key = idempotencyKey }, tx);
            await tx.CommitAsync();
            return Results.Conflict(new { error = "sold_out" });
        }

        var bookingId = Guid.NewGuid();

        await conn.ExecuteAsync(
            "INSERT INTO bookings (booking_id, event_id, customer_id, status) VALUES (@bid, @eid, @cid, 'pending')",
            new { bid = bookingId, eid = eventGuid, cid = body.CustomerId }, tx);

        await conn.ExecuteAsync(
            "UPDATE idempotency_keys SET booking_id = @bid WHERE idempotency_key = @key",
            new { bid = bookingId, key = idempotencyKey }, tx);

        await tx.CommitAsync();

        return await ChargeAndFinalizeAsync(bookingId, evt, body.CustomerId, idempotencyKey, conn, payments);
    }

    private static async Task<IResult> RecoverAsync(
        IdempotencyKeyRow ik, NpgsqlConnection conn, PaymentClient payments)
    {
        if (ik.BookingId == null)
            return Results.StatusCode(500);

        var booking = await conn.QuerySingleOrDefaultAsync<BookingRow>(
            "SELECT booking_id, event_id, customer_id, status, charge_id FROM bookings WHERE booking_id = @id",
            new { id = ik.BookingId.Value });

        if (booking == null)
            return Results.StatusCode(500);

        if (booking.Status == "confirmed")
        {
            // DB updated but idempotency key record not finalized — fix it
            var confirmedBody = BuildConfirmedBody(booking.BookingId, booking.EventId, booking.CustomerId);
            await conn.ExecuteAsync(
                @"UPDATE idempotency_keys
                  SET status = 'done', response_status = 201, response_body = @body
                  WHERE idempotency_key = @key",
                new { body = confirmedBody, key = ik.IdempotencyKey });

            var elem = JsonSerializer.Deserialize<JsonElement>(confirmedBody);
            return Results.Json(elem, statusCode: 201);
        }

        if (booking.Status == "failed")
        {
            const string declinedBody = """{"error":"payment_declined"}""";
            await conn.ExecuteAsync(
                @"UPDATE idempotency_keys
                  SET status = 'done', response_status = 402, response_body = @body
                  WHERE idempotency_key = @key",
                new { body = declinedBody, key = ik.IdempotencyKey });

            return Results.Json(new { error = "payment_declined" }, statusCode: 402);
        }

        // Booking is still pending — retry charge using the same payment idempotency key
        // so the payment provider returns the original result without double-charging.
        var evt = await conn.QuerySingleAsync<EventRow>(
            "SELECT event_id, name, capacity, price_cents FROM events WHERE event_id = @id",
            new { id = booking.EventId });

        return await ChargeAndFinalizeAsync(
            booking.BookingId, evt, booking.CustomerId, ik.IdempotencyKey, conn, payments);
    }

    private static async Task<IResult> ChargeAndFinalizeAsync(
        Guid bookingId, EventRow evt, string customerId, string idempotencyKey,
        NpgsqlConnection conn, PaymentClient payments)
    {
        ChargeResult charge;
        try
        {
            // bookingId doubles as the payment provider idempotency key, ensuring
            // retries never create a second charge for the same booking attempt.
            charge = await payments.ChargeAsync(
                customerId, evt.PriceCents, bookingId.ToString(), bookingId.ToString());
        }
        catch
        {
            // Leave booking pending so the client can retry with the same idempotency key.
            return Results.StatusCode(502);
        }

        if (charge.Succeeded)
        {
            await conn.ExecuteAsync(
                "UPDATE bookings SET status = 'confirmed', charge_id = @cid WHERE booking_id = @bid",
                new { cid = charge.ChargeId, bid = bookingId });

            var responseBody = BuildConfirmedBody(bookingId, evt.EventId, customerId);

            await conn.ExecuteAsync(
                @"UPDATE idempotency_keys
                  SET status = 'done', response_status = 201, response_body = @body
                  WHERE idempotency_key = @key",
                new { body = responseBody, key = idempotencyKey });

            var elem = JsonSerializer.Deserialize<JsonElement>(responseBody);
            return Results.Json(elem, statusCode: 201);
        }
        else
        {
            await conn.ExecuteAsync(
                "UPDATE bookings SET status = 'failed' WHERE booking_id = @bid",
                new { bid = bookingId });

            const string declinedBody = """{"error":"payment_declined"}""";
            await conn.ExecuteAsync(
                @"UPDATE idempotency_keys
                  SET status = 'done', response_status = 402, response_body = @body
                  WHERE idempotency_key = @key",
                new { body = declinedBody, key = idempotencyKey });

            return Results.Json(new { error = "payment_declined" }, statusCode: 402);
        }
    }

    private static IResult CachedResponse(IdempotencyKeyRow ik)
    {
        var elem = JsonSerializer.Deserialize<JsonElement>(ik.ResponseBody!);
        return Results.Json(elem, statusCode: ik.ResponseStatus!.Value);
    }

    private static string BuildConfirmedBody(Guid bookingId, Guid eventId, string customerId)
        => JsonSerializer.Serialize(new
        {
            bookingId = bookingId.ToString(),
            eventId = eventId.ToString(),
            customerId,
            status = "confirmed"
        });
}
