using Dapper;
using Npgsql;

namespace BookingService;

static class BookingsEndpoints
{
    public static async Task<IResult> CreateBooking(
        string eventId,
        HttpRequest request,
        CreateBookingRequest? body,
        NpgsqlDataSource db,
        PaymentClient payments)
    {
        // --- Validate inputs ---
        if (!request.Headers.TryGetValue("Idempotency-Key", out var keyValues)
            || string.IsNullOrWhiteSpace(keyValues.ToString()))
            return Results.BadRequest(new { error = "Idempotency-Key header is required" });

        var idempotencyKey = keyValues.ToString();

        if (body is null || string.IsNullOrWhiteSpace(body.CustomerId))
            return Results.BadRequest(new { error = "customerId is required" });

        if (!Guid.TryParse(eventId, out var eventGuid))
            return Results.NotFound();

        await using var conn = await db.OpenConnectionAsync();

        // --- Verify event exists ---
        var evt = await conn.QuerySingleOrDefaultAsync<EventEntity>(
            "SELECT id AS Id, capacity AS Capacity, price_cents AS PriceCents FROM events WHERE id = @id",
            new { id = eventGuid });

        if (evt is null)
            return Results.NotFound();

        // --- Find or create booking (idempotency gate) ---
        // The UNIQUE constraint on idempotency_key guarantees at most one booking per key.
        // ON CONFLICT DO NOTHING lets concurrent requests fall through to the SELECT below.
        var newId = Guid.NewGuid();
        await conn.ExecuteAsync(
            """
            INSERT INTO bookings (id, event_id, customer_id, idempotency_key, status)
            VALUES (@id, @eventId, @customerId, @key, 'pending')
            ON CONFLICT (idempotency_key) DO NOTHING
            """,
            new { id = newId, eventId = eventGuid, customerId = body.CustomerId, key = idempotencyKey });

        var booking = await conn.QuerySingleAsync<BookingEntity>(
            """
            SELECT id          AS Id,
                   event_id    AS EventId,
                   customer_id AS CustomerId,
                   status      AS Status,
                   charge_id   AS ChargeId
            FROM bookings WHERE idempotency_key = @key
            """,
            new { key = idempotencyKey });

        // --- Return cached result for terminal states ---
        if (booking.Status == "confirmed")
            return ConfirmedResult(booking);
        if (booking.Status == "declined")
            return Results.Json(new { error = "payment_declined" }, statusCode: 402);
        if (booking.Status == "refunded")
            return Results.Json(new { error = "sold_out" }, statusCode: 409);

        // --- Status is 'pending': charge if not yet charged ---
        // Using booking.Id as the payment Idempotency-Key so a crash-and-retry
        // returns the same charge from the provider without a second debit.
        if (booking.ChargeId is null)
        {
            (bool Succeeded, string? ChargeId) charge;
            try
            {
                charge = await payments.ChargeAsync(
                    booking.CustomerId,
                    evt.PriceCents,
                    booking.Id.ToString(),
                    booking.Id.ToString());
            }
            catch
            {
                return Results.StatusCode(502);
            }

            if (!charge.Succeeded)
            {
                await conn.ExecuteAsync(
                    "UPDATE bookings SET status = 'declined' WHERE id = @id AND status = 'pending'",
                    new { id = booking.Id });
                return Results.Json(new { error = "payment_declined" }, statusCode: 402);
            }

            // Persist charge_id so a retry skips the payment step.
            await conn.ExecuteAsync(
                "UPDATE bookings SET charge_id = @chargeId WHERE id = @id",
                new { chargeId = charge.ChargeId, id = booking.Id });

            booking = booking with { ChargeId = charge.ChargeId };
        }

        // --- Atomically allocate a seat ---
        // Lock the event row to serialise seat allocation across both instances.
        // We count only OTHER confirmed bookings; if that fills capacity, refund and bail.
        bool soldOut = false;
        bool txDone  = false;

        try
        {
            await using var tx = await conn.BeginTransactionAsync();
            try
            {
                await conn.ExecuteScalarAsync<Guid>(
                    "SELECT id FROM events WHERE id = @id FOR UPDATE",
                    new { id = eventGuid }, tx);

                var otherConfirmed = await conn.ExecuteScalarAsync<long>(
                    """
                    SELECT COUNT(*) FROM bookings
                    WHERE event_id = @eventId AND status = 'confirmed' AND id != @bookingId
                    """,
                    new { eventId = eventGuid, bookingId = booking.Id }, tx);

                if (otherConfirmed >= evt.Capacity)
                {
                    soldOut = true;
                    await tx.RollbackAsync();
                    txDone = true;
                }
                else
                {
                    var rows = await conn.ExecuteAsync(
                        "UPDATE bookings SET status = 'confirmed' WHERE id = @id AND status = 'pending'",
                        new { id = booking.Id }, tx);

                    await tx.CommitAsync();
                    txDone = true;

                    // rows == 0 means a concurrent request with the same key already confirmed it.
                    if (rows == 0)
                    {
                        var currentStatus = await conn.ExecuteScalarAsync<string?>(
                            "SELECT status FROM bookings WHERE id = @id", new { id = booking.Id });
                        if (currentStatus != "confirmed")
                            return Results.StatusCode(500);
                    }
                }
            }
            catch
            {
                if (!txDone)
                    try { await tx.RollbackAsync(); } catch { /* ignore secondary error */ }
                return Results.StatusCode(500);
            }
        }
        catch
        {
            return Results.StatusCode(500);
        }

        if (soldOut)
        {
            // The payment went through but there's no seat; refund immediately.
            // If the refund call fails, we return 5xx so the client retries;
            // the retry will reach this branch again and attempt the refund once more.
            try
            {
                await payments.RefundAsync(booking.ChargeId!);
            }
            catch
            {
                return Results.StatusCode(502);
            }

            await conn.ExecuteAsync(
                "UPDATE bookings SET status = 'refunded' WHERE id = @id AND status = 'pending'",
                new { id = booking.Id });

            return Results.Json(new { error = "sold_out" }, statusCode: 409);
        }

        return ConfirmedResult(booking);
    }

    static IResult ConfirmedResult(BookingEntity b) =>
        Results.Json(new
        {
            bookingId  = b.Id.ToString(),
            eventId    = b.EventId.ToString(),
            customerId = b.CustomerId,
            status     = "confirmed"
        }, statusCode: 201);
}
