using Dapper;
using Npgsql;

namespace BookingService;

static class BookingEndpoints
{
    public static async Task<IResult> CreateBooking(
        string eventId,
        HttpRequest httpRequest,
        CreateBookingRequest? body,
        NpgsqlDataSource db,
        PaymentClient payments)
    {
        if (!httpRequest.Headers.TryGetValue("Idempotency-Key", out var keyValues)
            || string.IsNullOrWhiteSpace(keyValues.FirstOrDefault()))
            return Results.BadRequest(new { error = "missing_idempotency_key" });

        var idempotencyKey = keyValues.First()!;

        if (body is null || string.IsNullOrWhiteSpace(body.CustomerId))
            return Results.BadRequest(new { error = "missing_customer_id" });

        if (!Guid.TryParse(eventId, out var eventGuid))
            return Results.NotFound();

        await using var conn = await db.OpenConnectionAsync();

        // Idempotency: return stored result if we have already processed this key.
        var existing = await conn.QuerySingleOrDefaultAsync<BookingRow>(
            "SELECT * FROM bookings WHERE idempotency_key = @Key",
            new { Key = idempotencyKey });

        if (existing is not null)
            return await ReplayOrRecover(existing, eventId, db, payments);

        // Lock the event row so concurrent requests serialise the capacity check + insert.
        await using var tx = await conn.BeginTransactionAsync();

        var evt = await conn.QuerySingleOrDefaultAsync<EventInfoRow>(
            "SELECT event_id, capacity, price_cents FROM events WHERE event_id = @Id FOR UPDATE",
            new { Id = eventGuid }, transaction: tx);

        if (evt is null)
        {
            await tx.RollbackAsync();
            return Results.NotFound();
        }

        // Count pending + confirmed together so an in-flight booking holds the seat.
        var occupied = await conn.ExecuteScalarAsync<int>(
            """
            SELECT COUNT(*)
            FROM bookings
            WHERE event_id = @EventId
              AND status IN ('pending', 'confirmed')
            """,
            new { EventId = eventGuid }, transaction: tx);

        if (occupied >= evt.Capacity)
        {
            // Store the sold-out outcome so the same key returns the same 409.
            await conn.ExecuteAsync(
                """
                INSERT INTO bookings (event_id, customer_id, status, idempotency_key)
                VALUES (@EventId, @CustomerId, 'sold_out', @Key)
                """,
                new { EventId = eventGuid, CustomerId = body.CustomerId, Key = idempotencyKey },
                transaction: tx);
            await tx.CommitAsync();
            return Results.Conflict(new { error = "sold_out" });
        }

        // Reserve the seat as 'pending'. The booking_id doubles as the payment idempotency
        // key, which makes retried charge calls safe.
        var bookingId = await conn.ExecuteScalarAsync<Guid>(
            """
            INSERT INTO bookings (event_id, customer_id, status, idempotency_key)
            VALUES (@EventId, @CustomerId, 'pending', @Key)
            RETURNING booking_id
            """,
            new { EventId = eventGuid, CustomerId = body.CustomerId, Key = idempotencyKey },
            transaction: tx);

        await tx.CommitAsync();
        // Lock is released; the connection is still open for the status update below.

        return await ChargeAndFinalise(
            conn, payments, bookingId, eventId, body.CustomerId, evt.PriceCents);
    }

    // -------------------------------------------------------------------------

    private static async Task<IResult> ReplayOrRecover(
        BookingRow existing,
        string eventId,
        NpgsqlDataSource db,
        PaymentClient payments)
    {
        switch (existing.Status)
        {
            case "confirmed":
                return BookingCreated(existing.BookingId, eventId, existing.CustomerId);

            case "failed":
                return PaymentDeclined();

            case "sold_out":
                return Results.Conflict(new { error = "sold_out" });

            case "pending":
                // The first attempt either crashed between inserting pending and updating the
                // status, or the payment call is still in flight on another instance. Recover by
                // querying the payment provider for a charge using the booking_id as reference.
                return await RecoverPending(existing, eventId, db, payments);

            default:
                return Results.StatusCode(500);
        }
    }

    private static async Task<IResult> RecoverPending(
        BookingRow booking,
        string eventId,
        NpgsqlDataSource db,
        PaymentClient payments)
    {
        // Check whether the payment provider already processed a charge for this booking.
        List<ChargeInfo> charges;
        try
        {
            charges = await payments.GetChargesByReferenceAsync(booking.BookingId.ToString());
        }
        catch
        {
            return Results.StatusCode(503);
        }

        var succeeded = charges.FirstOrDefault(c => c.Status == "succeeded");
        if (succeeded is not null)
        {
            await using var conn = await db.OpenConnectionAsync();
            await conn.ExecuteAsync(
                """
                UPDATE bookings
                SET status = 'confirmed', charge_id = @ChargeId
                WHERE booking_id = @BookingId AND status = 'pending'
                """,
                new { ChargeId = succeeded.ChargeId, BookingId = booking.BookingId });

            return BookingCreated(booking.BookingId, eventId, booking.CustomerId);
        }

        // No succeeded charge found — try (or re-try) the charge using the same booking_id as
        // idempotency key. The payment provider's idempotency guarantee prevents double-charging.
        await using var conn2 = await db.OpenConnectionAsync();
        var evt = await conn2.QuerySingleOrDefaultAsync<EventInfoRow>(
            "SELECT event_id, capacity, price_cents FROM events WHERE event_id = @Id",
            new { Id = booking.EventId });

        if (evt is null)
            return Results.StatusCode(500);

        return await ChargeAndFinalise(
            conn2, payments, booking.BookingId, eventId, booking.CustomerId, evt.PriceCents);
    }

    private static async Task<IResult> ChargeAndFinalise(
        Npgsql.NpgsqlConnection conn,
        PaymentClient payments,
        Guid bookingId,
        string eventId,
        string customerId,
        int priceCents)
    {
        ChargeResult result;
        try
        {
            result = await payments.ChargeAsync(customerId, priceCents, bookingId.ToString(), bookingId.ToString());
        }
        catch
        {
            return Results.StatusCode(503);
        }

        if (result is ChargeResult.Succeeded success)
        {
            await conn.ExecuteAsync(
                "UPDATE bookings SET status = 'confirmed', charge_id = @ChargeId WHERE booking_id = @BookingId",
                new { ChargeId = success.ChargeId, BookingId = bookingId });

            return BookingCreated(bookingId, eventId, customerId);
        }

        if (result is ChargeResult.Declined)
        {
            await conn.ExecuteAsync(
                "UPDATE bookings SET status = 'failed' WHERE booking_id = @BookingId",
                new { BookingId = bookingId });

            return PaymentDeclined();
        }

        // Transient error (network failure, 5xx from provider, 409 key-in-use, etc.).
        // Leave booking as 'pending' so a retry can recover it.
        return Results.StatusCode(503);
    }

    // -------------------------------------------------------------------------

    private static IResult BookingCreated(Guid bookingId, string eventId, string customerId) =>
        Results.Created(
            $"/events/{eventId}/bookings/{bookingId}",
            new
            {
                bookingId  = bookingId.ToString(),
                eventId,
                customerId,
                status     = "confirmed"
            });

    private static IResult PaymentDeclined() =>
        Results.Json(new { error = "payment_declined" }, statusCode: 402);
}

record CreateBookingRequest(string? CustomerId);

class BookingRow
{
    public Guid    BookingId      { get; init; }
    public Guid    EventId        { get; init; }
    public string  CustomerId     { get; init; } = "";
    public string  Status         { get; init; } = "";
    public string  IdempotencyKey { get; init; } = "";
    public string? ChargeId       { get; init; }
}

class EventInfoRow
{
    public Guid EventId    { get; init; }
    public int  Capacity   { get; init; }
    public int  PriceCents { get; init; }
}
