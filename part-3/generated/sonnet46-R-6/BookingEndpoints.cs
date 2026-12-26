using Npgsql;
using System.Data;

public static class BookingEndpoints
{
    public static async Task<IResult> Create(
        string eventId,
        HttpRequest request,
        NpgsqlDataSource db,
        PaymentClient paymentClient)
    {
        var idempotencyKey = request.Headers["Idempotency-Key"].FirstOrDefault();
        if (string.IsNullOrWhiteSpace(idempotencyKey))
            return Results.BadRequest(new { error = "missing_idempotency_key" });

        BookingRequest? body;
        try { body = await request.ReadFromJsonAsync<BookingRequest>(); }
        catch { return Results.BadRequest(new { error = "invalid_body" }); }

        if (body == null || string.IsNullOrWhiteSpace(body.CustomerId))
            return Results.BadRequest(new { error = "missing_customer_id" });

        if (!Guid.TryParse(eventId, out var eventGuid))
            return Results.NotFound();

        return await ProcessBooking(eventGuid, body.CustomerId, idempotencyKey, db, paymentClient);
    }

    private static async Task<IResult> ProcessBooking(
        Guid eventId, string customerId, string idempotencyKey,
        NpgsqlDataSource db, PaymentClient paymentClient)
    {
        // Check whether this idempotency key was already used.
        var existing = await GetExistingBooking(db, idempotencyKey);
        if (existing != null)
        {
            return existing.Status switch
            {
                "confirmed" => BookingCreatedResult(existing.BookingId, existing.EventId, existing.CustomerId),
                "payment_declined" => Results.Json(new { error = "payment_declined" }, statusCode: 402),
                "sold_out" => Results.Conflict(new { error = "sold_out" }),
                // A previous attempt created the booking but did not finish — retry payment.
                "pending" => await RetryPendingBooking(db, paymentClient, existing),
                _ => Results.StatusCode(500)
            };
        }

        // Begin a transaction and lock the event row so that seat allocation is serialised
        // across all service instances sharing the same database.
        await using var conn = await db.OpenConnectionAsync();
        await using var tx = await conn.BeginTransactionAsync(IsolationLevel.ReadCommitted);

        try
        {
            var ev = await GetEventForUpdate(conn, tx, eventId);
            if (ev == null)
            {
                await tx.RollbackAsync();
                return Results.NotFound();
            }

            // Count confirmed + recent pending bookings. Pending bookings older than 1 hour
            // are excluded so that abandoned reservations (e.g. after a crash with no retry)
            // do not permanently block capacity.
            var activeCount = await CountActiveBookings(conn, tx, eventId);

            var bookingId = Guid.NewGuid();

            if (activeCount >= ev.Capacity)
            {
                bool soldOutInserted = await TryInsertBooking(conn, tx, bookingId, eventId, customerId, "sold_out", idempotencyKey);
                await tx.CommitAsync();

                if (!soldOutInserted)
                {
                    // Another concurrent request with the same key already committed — re-read it.
                    return await ProcessBooking(eventId, customerId, idempotencyKey, db, paymentClient);
                }

                return Results.Conflict(new { error = "sold_out" });
            }

            bool inserted = await TryInsertBooking(conn, tx, bookingId, eventId, customerId, "pending", idempotencyKey);
            await tx.CommitAsync();

            if (!inserted)
            {
                // Race: another concurrent request with the same idempotency key committed first.
                return await ProcessBooking(eventId, customerId, idempotencyKey, db, paymentClient);
            }

            return await ProcessPaymentAndUpdate(db, paymentClient, bookingId, eventId, customerId, ev.PriceCents, idempotencyKey);
        }
        catch
        {
            try { await tx.RollbackAsync(); } catch { /* ignore rollback errors */ }
            throw;
        }
    }

    private static async Task<IResult> RetryPendingBooking(
        NpgsqlDataSource db, PaymentClient paymentClient, BookingRecord booking)
    {
        // The payment provider keeps idempotency keys for at least 24 hours. Beyond that the
        // key may have been purged and a retry would trigger a fresh charge; refuse instead.
        if (booking.CreatedAt < DateTime.UtcNow.AddHours(-23))
            return Results.StatusCode(500);

        return await ProcessPaymentAndUpdate(
            db, paymentClient,
            booking.BookingId, booking.EventId, booking.CustomerId,
            booking.PriceCents, booking.IdempotencyKey);
    }

    private static async Task<IResult> ProcessPaymentAndUpdate(
        NpgsqlDataSource db, PaymentClient paymentClient,
        Guid bookingId, Guid eventId, string customerId, int priceCents, string idempotencyKey)
    {
        var result = await paymentClient.ChargeAsync(customerId, priceCents, bookingId.ToString(), idempotencyKey);

        switch (result.Status)
        {
            case ChargeStatus.Succeeded:
                await UpdateBookingStatus(db, bookingId, "confirmed", result.ChargeId);
                return BookingCreatedResult(bookingId, eventId, customerId);

            case ChargeStatus.Declined:
                await UpdateBookingStatus(db, bookingId, "payment_declined", null);
                return Results.Json(new { error = "payment_declined" }, statusCode: 402);

            case ChargeStatus.InUse:
                // Payment provider is still processing this key; ask the client to retry.
                return Results.StatusCode(503);

            default:
                // Unknown error; booking stays pending so the client can retry safely.
                return Results.StatusCode(502);
        }
    }

    private static IResult BookingCreatedResult(Guid bookingId, Guid eventId, string customerId) =>
        Results.Created(
            $"/events/{eventId}/bookings/{bookingId}",
            new
            {
                bookingId = bookingId.ToString(),
                eventId = eventId.ToString(),
                customerId,
                status = "confirmed"
            });

    // ── Database helpers ────────────────────────────────────────────────────────

    private static async Task<BookingRecord?> GetExistingBooking(NpgsqlDataSource db, string idempotencyKey)
    {
        await using var conn = await db.OpenConnectionAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT b.booking_id, b.event_id, b.customer_id, b.status, b.charge_id,
                   b.idempotency_key, b.created_at, e.price_cents
            FROM bookings b
            JOIN events e ON e.event_id = b.event_id
            WHERE b.idempotency_key = @key
            """;
        cmd.Parameters.AddWithValue("key", idempotencyKey);

        await using var reader = await cmd.ExecuteReaderAsync();
        if (!await reader.ReadAsync()) return null;

        return new BookingRecord(
            reader.GetGuid(0),
            reader.GetGuid(1),
            reader.GetString(2),
            reader.GetString(3),
            reader.IsDBNull(4) ? null : reader.GetString(4),
            reader.GetString(5),
            reader.GetDateTime(6),
            reader.GetInt32(7));
    }

    private static async Task<EventRecord?> GetEventForUpdate(
        NpgsqlConnection conn, NpgsqlTransaction tx, Guid eventId)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT event_id, capacity, price_cents FROM events WHERE event_id = @id FOR UPDATE";
        cmd.Parameters.AddWithValue("id", eventId);

        await using var reader = await cmd.ExecuteReaderAsync();
        if (!await reader.ReadAsync()) return null;
        return new EventRecord(reader.GetGuid(0), reader.GetInt32(1), reader.GetInt32(2));
    }

    private static async Task<long> CountActiveBookings(
        NpgsqlConnection conn, NpgsqlTransaction tx, Guid eventId)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT COUNT(*) FROM bookings
            WHERE event_id = @eventId
              AND (
                status = 'confirmed'
                OR (status = 'pending' AND created_at > NOW() - INTERVAL '1 hour')
              )
            """;
        cmd.Parameters.AddWithValue("eventId", eventId);
        return (long)(await cmd.ExecuteScalarAsync())!;
    }

    private static async Task<bool> TryInsertBooking(
        NpgsqlConnection conn, NpgsqlTransaction tx,
        Guid bookingId, Guid eventId, string customerId, string status, string idempotencyKey)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO bookings (booking_id, event_id, customer_id, status, idempotency_key)
            VALUES (@id, @eventId, @customerId, @status, @key)
            ON CONFLICT (idempotency_key) DO NOTHING
            """;
        cmd.Parameters.AddWithValue("id", bookingId);
        cmd.Parameters.AddWithValue("eventId", eventId);
        cmd.Parameters.AddWithValue("customerId", customerId);
        cmd.Parameters.AddWithValue("status", status);
        cmd.Parameters.AddWithValue("key", idempotencyKey);

        return await cmd.ExecuteNonQueryAsync() == 1;
    }

    private static async Task UpdateBookingStatus(
        NpgsqlDataSource db, Guid bookingId, string status, string? chargeId)
    {
        await using var conn = await db.OpenConnectionAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE bookings SET status = @status, charge_id = @chargeId WHERE booking_id = @id";
        cmd.Parameters.AddWithValue("status", status);
        cmd.Parameters.AddWithValue("chargeId", (object?)chargeId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("id", bookingId);
        await cmd.ExecuteNonQueryAsync();
    }
}

public record BookingRequest(string CustomerId);

record BookingRecord(
    Guid BookingId,
    Guid EventId,
    string CustomerId,
    string Status,
    string? ChargeId,
    string IdempotencyKey,
    DateTime CreatedAt,
    int PriceCents);

record EventRecord(Guid EventId, int Capacity, int PriceCents);
