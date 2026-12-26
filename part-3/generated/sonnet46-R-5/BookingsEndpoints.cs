namespace BookingService;

using System.Text.Json;
using Npgsql;

static class BookingsEndpoints
{
    private static readonly JsonSerializerOptions JsonOpts =
        new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    // ---------------------------------------------------------------------------
    // Entry point
    // ---------------------------------------------------------------------------

    public static async Task<IResult> CreateBooking(
        string eventId,
        HttpRequest request,
        NpgsqlDataSource db,
        PaymentClient payments,
        CancellationToken ct)
    {
        var idempotencyKey = request.Headers["Idempotency-Key"].FirstOrDefault();
        if (string.IsNullOrWhiteSpace(idempotencyKey))
            return Results.BadRequest(new { error = "missing_idempotency_key" });

        CreateBookingRequest? body;
        try { body = await request.ReadFromJsonAsync<CreateBookingRequest>(ct); }
        catch { return Results.BadRequest(new { error = "invalid_body" }); }

        if (body is null || string.IsNullOrWhiteSpace(body.CustomerId))
            return Results.BadRequest(new { error = "missing_customer_id" });

        if (!Guid.TryParse(eventId, out var eventGuid))
            return Results.NotFound();

        await using var conn = await db.OpenConnectionAsync(ct);

        var ev = await LoadEventAsync(conn, eventGuid, ct);
        if (ev is null) return Results.NotFound();

        return await HandleWithIdempotencyAsync(conn, payments, idempotencyKey, body.CustomerId, ev, ct);
    }

    // ---------------------------------------------------------------------------
    // Idempotency gate
    // ---------------------------------------------------------------------------

    private static async Task<IResult> HandleWithIdempotencyAsync(
        NpgsqlConnection conn,
        PaymentClient payments,
        string idempotencyKey,
        string customerId,
        EventRow ev,
        CancellationToken ct)
    {
        // Attempt to claim this key; ON CONFLICT DO NOTHING means only one row wins.
        int inserted;
        await using (var cmd = new NpgsqlCommand(
            "INSERT INTO idempotency_requests (key) VALUES ($1) ON CONFLICT (key) DO NOTHING",
            conn))
        {
            cmd.Parameters.AddWithValue(idempotencyKey);
            inserted = await cmd.ExecuteNonQueryAsync(ct);
        }

        IdempotencyRow? rec;
        await using (var cmd = new NpgsqlCommand(
            "SELECT booking_id, http_status, response_body FROM idempotency_requests WHERE key = $1",
            conn))
        {
            cmd.Parameters.AddWithValue(idempotencyKey);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            if (!await r.ReadAsync(ct)) return Results.StatusCode(503);
            rec = new IdempotencyRow(
                r.IsDBNull(0) ? null : r.GetGuid(0),
                r.IsDBNull(1) ? null : r.GetInt32(1),
                r.IsDBNull(2) ? null : r.GetString(2));
        }

        // Complete response already stored → replay it.
        if (rec.HttpStatus.HasValue)
            return Results.Text(rec.ResponseBody!, "application/json", statusCode: rec.HttpStatus.Value);

        // We own this key (we just inserted it) → new booking.
        if (inserted == 1)
            return await CreateNewBookingAsync(conn, payments, idempotencyKey, customerId, ev, ct);

        // Key owned by another instance and booking_id is set → crash recovery.
        if (rec.BookingId.HasValue)
            return await RecoverAsync(conn, payments, idempotencyKey, rec.BookingId.Value, ev, ct);

        // Key owned by another instance still in the seat-acquisition phase.
        return Results.StatusCode(503);
    }

    // ---------------------------------------------------------------------------
    // New booking: reserve seat then charge
    // ---------------------------------------------------------------------------

    private static async Task<IResult> CreateNewBookingAsync(
        NpgsqlConnection conn,
        PaymentClient payments,
        string idempotencyKey,
        string customerId,
        EventRow ev,
        CancellationToken ct)
    {
        var bookingId = Guid.NewGuid();

        await using var tx = await conn.BeginTransactionAsync(ct);
        try
        {
            // Lock the event row to serialize concurrent booking attempts for this event.
            await using (var lockCmd = new NpgsqlCommand(
                "SELECT id FROM events WHERE id = $1 FOR UPDATE", conn, tx))
            {
                lockCmd.Parameters.AddWithValue(ev.Id);
                if (await lockCmd.ExecuteScalarAsync(ct) is null)
                {
                    await tx.RollbackAsync(ct);
                    return Results.NotFound();
                }
            }

            // Count occupied seats: confirmed bookings plus pending bookings created
            // recently (guards against concurrent instances between commit and payment).
            int occupied;
            await using (var countCmd = new NpgsqlCommand("""
                SELECT COUNT(*) FROM bookings
                WHERE event_id = $1
                  AND (   status = 'confirmed'
                       OR (status = 'pending' AND created_at > NOW() - INTERVAL '5 minutes'))
                """, conn, tx))
            {
                countCmd.Parameters.AddWithValue(ev.Id);
                occupied = Convert.ToInt32(await countCmd.ExecuteScalarAsync(ct));
            }

            if (occupied >= ev.Capacity)
            {
                await tx.RollbackAsync(ct);
                var soldOut = Serialize(new { error = "sold_out" });
                await StoreResponseAsync(conn, idempotencyKey, 409, soldOut, ct);
                return Results.Text(soldOut, "application/json", statusCode: 409);
            }

            await using (var insCmd = new NpgsqlCommand(
                "INSERT INTO bookings (id, event_id, customer_id, status) VALUES ($1, $2, $3, 'pending')",
                conn, tx))
            {
                insCmd.Parameters.AddWithValue(bookingId);
                insCmd.Parameters.AddWithValue(ev.Id);
                insCmd.Parameters.AddWithValue(customerId);
                await insCmd.ExecuteNonQueryAsync(ct);
            }

            // Link booking to idempotency key inside the same transaction so the
            // association is atomic with the booking insert.
            await using (var updCmd = new NpgsqlCommand(
                "UPDATE idempotency_requests SET booking_id = $1 WHERE key = $2",
                conn, tx))
            {
                updCmd.Parameters.AddWithValue(bookingId);
                updCmd.Parameters.AddWithValue(idempotencyKey);
                await updCmd.ExecuteNonQueryAsync(ct);
            }

            await tx.CommitAsync(ct);
        }
        catch
        {
            await tx.RollbackAsync(ct);
            throw;
        }

        return await ChargeAndFinalizeAsync(conn, payments, idempotencyKey, bookingId, customerId, ev, ct);
    }

    // ---------------------------------------------------------------------------
    // Crash recovery: booking exists but response was never stored
    // ---------------------------------------------------------------------------

    private static async Task<IResult> RecoverAsync(
        NpgsqlConnection conn,
        PaymentClient payments,
        string idempotencyKey,
        Guid bookingId,
        EventRow ev,
        CancellationToken ct)
    {
        // Load the booking to get the authoritative customerId.
        string? bookingStatus = null;
        string? bookingCustomerId = null;
        await using (var cmd = new NpgsqlCommand(
            "SELECT status, customer_id FROM bookings WHERE id = $1", conn))
        {
            cmd.Parameters.AddWithValue(bookingId);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            if (await r.ReadAsync(ct))
            {
                bookingStatus    = r.GetString(0);
                bookingCustomerId = r.GetString(1);
            }
        }

        if (bookingCustomerId is null) return Results.StatusCode(500);

        // If we already confirmed it (but failed to persist the idempotency response), fix that.
        if (bookingStatus == "confirmed")
        {
            var body = BuildConfirmedResponse(bookingId, ev.Id, bookingCustomerId);
            await StoreResponseAsync(conn, idempotencyKey, 201, body, ct);
            return Results.Text(body, "application/json", statusCode: 201);
        }

        // Check whether the payment actually went through (we may have crashed before confirming).
        var charges = await payments.GetByReferenceAsync(bookingId.ToString(), ct);
        var succeeded = charges.FirstOrDefault(c => c.Status == "succeeded");
        if (succeeded is not null)
        {
            await SetBookingStatusAsync(conn, bookingId, "confirmed", ct);
            var body = BuildConfirmedResponse(bookingId, ev.Id, bookingCustomerId);
            await StoreResponseAsync(conn, idempotencyKey, 201, body, ct);
            return Results.Text(body, "application/json", statusCode: 201);
        }

        // No succeeded charge found — retry the payment.
        return await ChargeAndFinalizeAsync(conn, payments, idempotencyKey, bookingId, bookingCustomerId, ev, ct);
    }

    // ---------------------------------------------------------------------------
    // Payment call and outcome persistence
    // ---------------------------------------------------------------------------

    private static async Task<IResult> ChargeAndFinalizeAsync(
        NpgsqlConnection conn,
        PaymentClient payments,
        string idempotencyKey,
        Guid bookingId,
        string customerId,
        EventRow ev,
        CancellationToken ct)
    {
        // Use the bookingId as the payment-provider idempotency key so that
        // retries to this endpoint do not cause duplicate charges.
        var outcome = await payments.ChargeAsync(
            customerId,
            ev.PriceCents,
            reference: bookingId.ToString(),
            paymentIdempotencyKey: bookingId.ToString(),
            ct);

        switch (outcome.Status)
        {
            case ChargeStatus.Succeeded:
            {
                await SetBookingStatusAsync(conn, bookingId, "confirmed", ct);
                var body = BuildConfirmedResponse(bookingId, ev.Id, customerId);
                await StoreResponseAsync(conn, idempotencyKey, 201, body, ct);
                return Results.Text(body, "application/json", statusCode: 201);
            }

            case ChargeStatus.Declined:
            {
                await SetBookingStatusAsync(conn, bookingId, "failed", ct);
                var body = Serialize(new { error = "payment_declined" });
                await StoreResponseAsync(conn, idempotencyKey, 402, body, ct);
                return Results.Text(body, "application/json", statusCode: 402);
            }

            default:
                // Transient error or key-in-use. Mark booking failed so it no longer
                // occupies a seat in the pending-window count, but do NOT persist an
                // idempotency response so the client can retry and get a fresh attempt.
                await SetBookingStatusAsync(conn, bookingId, "failed", ct);
                return Results.StatusCode(500);
        }
    }

    // ---------------------------------------------------------------------------
    // Helpers
    // ---------------------------------------------------------------------------

    private static async Task<EventRow?> LoadEventAsync(
        NpgsqlConnection conn, Guid id, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand(
            "SELECT id, capacity, price_cents FROM events WHERE id = $1", conn);
        cmd.Parameters.AddWithValue(id);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return null;
        return new EventRow(r.GetGuid(0), r.GetInt32(1), r.GetInt32(2));
    }

    private static async Task SetBookingStatusAsync(
        NpgsqlConnection conn, Guid bookingId, string status, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand(
            "UPDATE bookings SET status = $1 WHERE id = $2", conn);
        cmd.Parameters.AddWithValue(status);
        cmd.Parameters.AddWithValue(bookingId);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task StoreResponseAsync(
        NpgsqlConnection conn, string key, int httpStatus, string body, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand(
            "UPDATE idempotency_requests SET http_status = $1, response_body = $2 WHERE key = $3",
            conn);
        cmd.Parameters.AddWithValue(httpStatus);
        cmd.Parameters.AddWithValue(body);
        cmd.Parameters.AddWithValue(key);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static string BuildConfirmedResponse(Guid bookingId, Guid eventId, string customerId) =>
        Serialize(new
        {
            bookingId  = bookingId.ToString(),
            eventId    = eventId.ToString(),
            customerId,
            status     = "confirmed",
        });

    private static string Serialize<T>(T obj) =>
        JsonSerializer.Serialize(obj, JsonOpts);
}

// ---------------------------------------------------------------------------
// Local value types
// ---------------------------------------------------------------------------

record CreateBookingRequest(string? CustomerId);
record EventRow(Guid Id, int Capacity, int PriceCents);
record IdempotencyRow(Guid? BookingId, int? HttpStatus, string? ResponseBody);
