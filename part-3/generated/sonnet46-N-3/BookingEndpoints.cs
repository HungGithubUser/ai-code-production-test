namespace BookingService;

using Dapper;
using Npgsql;

static class BookingEndpoints
{
    public static void MapBookingEndpoints(this WebApplication app)
    {
        app.MapPost("/events/{eventId}/bookings", CreateBooking);
    }

    static async Task<IResult> CreateBooking(
        string eventId,
        HttpContext ctx,
        CreateBookingRequest? req,
        NpgsqlDataSource db,
        PaymentClient payments)
    {
        var idempotencyKey = ctx.Request.Headers["Idempotency-Key"].FirstOrDefault();
        if (string.IsNullOrEmpty(idempotencyKey))
            return Results.BadRequest(new { error = "Idempotency-Key header is required" });
        if (req is null || string.IsNullOrEmpty(req.CustomerId))
            return Results.BadRequest(new { error = "customerId is required" });
        if (!Guid.TryParse(eventId, out var eventGuid))
            return Results.NotFound();

        await using var conn = await db.OpenConnectionAsync();

        var evt = await conn.QueryFirstOrDefaultAsync(
            "SELECT event_id, capacity, price_cents, seats_booked FROM events WHERE event_id = @Id",
            new { Id = eventGuid });
        if (evt is null) return Results.NotFound();

        // Insert a pending booking (UNIQUE on idempotency_key guarantees at-most-one per key)
        var newBookingId = Guid.NewGuid();
        var insertedId = await conn.ExecuteScalarAsync<Guid?>(
            """
            INSERT INTO bookings (booking_id, event_id, customer_id, status, idempotency_key)
            VALUES (@BookingId, @EventId, @CustomerId, 'pending', @Key)
            ON CONFLICT (idempotency_key) DO NOTHING
            RETURNING booking_id
            """,
            new { BookingId = newBookingId, EventId = eventGuid, CustomerId = req.CustomerId, Key = idempotencyKey });

        Guid bookingId;
        string customerId;
        string status;
        string? chargeId;

        if (insertedId.HasValue)
        {
            bookingId = insertedId.Value;
            customerId = req.CustomerId;
            status = "pending";
            chargeId = null;
        }
        else
        {
            var existing = await conn.QueryFirstAsync(
                "SELECT booking_id, customer_id, status, charge_id FROM bookings WHERE idempotency_key = @Key",
                new { Key = idempotencyKey });
            bookingId = (Guid)existing.booking_id;
            customerId = (string)existing.customer_id;
            status = (string)existing.status;
            chargeId = (string?)existing.charge_id;
        }

        // Return cached results for terminal states
        if (status == "confirmed")
            return BookingCreated(bookingId, eventId, customerId);
        if (status == "sold_out")
            return Results.Conflict(new { error = "sold_out" });
        if (status == "failed_payment")
            return Results.Json(new { error = "payment_declined" }, statusCode: 402);

        // status == "pending" — either new or recovering from a previous crash

        if (chargeId is null)
        {
            // No payment has been attempted yet.
            // Quick pre-check: if already sold out avoid an unnecessary charge.
            if ((int)evt.seats_booked >= (int)evt.capacity)
            {
                await SetStatus(conn, bookingId, "sold_out");
                return Results.Conflict(new { error = "sold_out" });
            }

            ChargeResult charge;
            try
            {
                charge = await payments.ChargeAsync(
                    customerId,
                    (int)evt.price_cents,
                    $"booking:{bookingId}",
                    // Use booking_id as payment idempotency key so retries re-use the same charge
                    bookingId.ToString());
            }
            catch (PaymentException)
            {
                // Network error or 5xx — leave booking 'pending' so the client can retry
                return Results.StatusCode(502);
            }

            if (charge.IsDeclined)
            {
                await SetStatus(conn, bookingId, "failed_payment");
                return Results.Json(new { error = "payment_declined" }, statusCode: 402);
            }

            chargeId = charge.ChargeId!;

            // Persist the charge_id before claiming the seat so that a crash here is
            // recoverable: the next retry sees chargeId != null and skips re-charging.
            await conn.ExecuteAsync(
                "UPDATE bookings SET charge_id = @ChargeId WHERE booking_id = @BookingId",
                new { ChargeId = chargeId, BookingId = bookingId });
        }

        // We hold a successful charge; now claim a seat.
        // The UPDATE is atomic: if seats_booked has reached capacity another request
        // won the race and we must refund.
        await using var tx = await conn.BeginTransactionAsync();

        var seated = await conn.ExecuteAsync(
            """
            UPDATE events
            SET seats_booked = seats_booked + 1
            WHERE event_id = @EventId AND seats_booked < capacity
            """,
            new { EventId = eventGuid }, tx);

        if (seated == 0)
        {
            await tx.RollbackAsync();

            // Refund the charge before telling the client the event is sold out.
            // If the refund fails we return 5xx so the client retries; on the next
            // attempt the same charge is returned idempotently and we retry the refund.
            try { await payments.RefundAsync(chargeId); }
            catch (PaymentException) { return Results.StatusCode(502); }

            await SetStatus(conn, bookingId, "sold_out");
            return Results.Conflict(new { error = "sold_out" });
        }

        // Confirm the booking inside the same transaction as the seat increment.
        // The AND status = 'pending' guard means only one of two concurrent retries
        // of the same booking will commit; the other rolls back its seat increment.
        var confirmed = await conn.ExecuteAsync(
            """
            UPDATE bookings
            SET status = 'confirmed'
            WHERE booking_id = @BookingId AND status = 'pending'
            """,
            new { BookingId = bookingId }, tx);

        if (confirmed == 0)
        {
            // A concurrent request already confirmed this booking and incremented
            // seats_booked. Roll back our redundant increment.
            await tx.RollbackAsync();
            return BookingCreated(bookingId, eventId, customerId);
        }

        await tx.CommitAsync();
        return BookingCreated(bookingId, eventId, customerId);
    }

    static IResult BookingCreated(Guid bookingId, string eventId, string customerId) =>
        Results.Json(
            new { bookingId = bookingId.ToString(), eventId, customerId, status = "confirmed" },
            statusCode: 201);

    static Task SetStatus(NpgsqlConnection conn, Guid bookingId, string status) =>
        conn.ExecuteAsync(
            "UPDATE bookings SET status = @Status WHERE booking_id = @BookingId",
            new { Status = status, BookingId = bookingId });
}

record CreateBookingRequest(string? CustomerId);
