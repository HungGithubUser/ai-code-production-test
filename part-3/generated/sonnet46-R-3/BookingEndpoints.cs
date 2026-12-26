namespace BookingService;

using System.Text;
using System.Text.Json;
using Dapper;
using Npgsql;

internal static class BookingEndpoints
{
    // Reuse options instance to avoid allocating per call.
    private static readonly JsonSerializerOptions JsonWebOpts =
        new(JsonSerializerDefaults.Web);

    internal static void Map(WebApplication app)
    {
        app.MapPost("/events/{eventId}/bookings", Create);
    }

    private static async Task<IResult> Create(
        string            eventId,
        HttpRequest       request,
        NpgsqlDataSource  db,
        PaymentClient     paymentClient,
        CancellationToken ct)
    {
        // ── Validate Idempotency-Key header ──────────────────────────────────
        if (!request.Headers.TryGetValue("Idempotency-Key", out var ikvs)
            || string.IsNullOrWhiteSpace(ikvs))
        {
            return Results.BadRequest(new ErrorResponse("Idempotency-Key header is required"));
        }
        var idempotencyKey = ikvs.ToString();

        // ── Parse request body ───────────────────────────────────────────────
        BookingRequest? body;
        try { body = await request.ReadFromJsonAsync<BookingRequest>(ct); }
        catch { return Results.BadRequest(new ErrorResponse("invalid request body")); }

        if (body is null || string.IsNullOrWhiteSpace(body.CustomerId))
            return Results.BadRequest(new ErrorResponse("customerId is required"));

        if (!Guid.TryParse(eventId, out var eventGuid))
            return Results.NotFound();

        var customerId = body.CustomerId;

        await using var conn = await db.OpenConnectionAsync(ct);

        // ── Idempotency check ────────────────────────────────────────────────
        var existing = await conn.QueryFirstOrDefaultAsync<DbBooking>(
            """
            SELECT booking_id      AS BookingId,
                   event_id        AS EventId,
                   customer_id     AS CustomerId,
                   status          AS Status,
                   amount_cents    AS AmountCents,
                   charge_id       AS ChargeId,
                   response_status AS ResponseStatus,
                   response_body   AS ResponseBody
            FROM bookings
            WHERE idempotency_key = @key
            """,
            new { key = idempotencyKey });

        if (existing is not null)
        {
            return existing.Status switch
            {
                // Terminal states: return the cached response verbatim.
                "confirmed" or "payment_declined" or "sold_out"
                    => CachedResponse(existing.ResponseStatus!.Value, existing.ResponseBody!),

                // Pending: a previous request started payment but never finished (5xx/crash).
                // Re-attempt the charge; the payment provider deduplicates via idempotency key.
                "pending"
                    => await ProcessCharge(conn, existing.BookingId, existing.EventId,
                                           existing.CustomerId, existing.AmountCents,
                                           paymentClient, ct),

                _ => Results.StatusCode(500)
            };
        }

        // ── Atomic seat check + reservation inside a serialising lock ────────
        await using var txn = await conn.BeginTransactionAsync(ct);

        try
        {
            // Lock the event row so concurrent requests for the same event are serialised.
            var evt = await conn.QueryFirstOrDefaultAsync<DbEvent>(
                """
                SELECT event_id    AS EventId,
                       capacity    AS Capacity,
                       price_cents AS PriceCents
                FROM events
                WHERE event_id = @id
                FOR UPDATE
                """,
                new { id = eventGuid }, txn);

            if (evt is null)
            {
                await txn.RollbackAsync(ct);
                return Results.NotFound();
            }

            // Count confirmed + in-flight pending bookings.
            var activeCount = await conn.ExecuteScalarAsync<int>(
                """
                SELECT COUNT(*)
                FROM bookings
                WHERE event_id = @id
                  AND status IN ('confirmed', 'pending')
                """,
                new { id = eventGuid }, txn);

            var bookingId = Guid.NewGuid();

            if (activeCount >= evt.Capacity)
            {
                // No seat available – cache the sold_out result for this key so retries are consistent.
                const string soldOutBody = """{"error":"sold_out"}""";
                await conn.ExecuteAsync(
                    """
                    INSERT INTO bookings
                        (booking_id, event_id, customer_id, idempotency_key,
                         status, amount_cents, response_status, response_body)
                    VALUES
                        (@bookingId, @eventId, @customerId, @key,
                         'sold_out', 0, 409, @body)
                    """,
                    new { bookingId, eventId = eventGuid, customerId, key = idempotencyKey, body = soldOutBody },
                    txn);
                await txn.CommitAsync(ct);
                return Results.Json(new ErrorResponse("sold_out"), statusCode: 409);
            }

            // Reserve a seat with a pending booking.
            await conn.ExecuteAsync(
                """
                INSERT INTO bookings
                    (booking_id, event_id, customer_id, idempotency_key,
                     status, amount_cents)
                VALUES
                    (@bookingId, @eventId, @customerId, @key,
                     'pending', @amountCents)
                """,
                new { bookingId, eventId = eventGuid, customerId, key = idempotencyKey, amountCents = evt.PriceCents },
                txn);
            await txn.CommitAsync(ct);

            // Transaction committed; seat is provisionally reserved.
            // Now call the payment provider outside the transaction.
            return await ProcessCharge(conn, bookingId, eventGuid, customerId, evt.PriceCents, paymentClient, ct);
        }
        catch (NpgsqlException ex) when (ex.SqlState == "23505") // unique_violation on idempotency_key
        {
            // Another concurrent request with the same key already inserted – treat as transient 5xx.
            try { await txn.RollbackAsync(ct); } catch { /* best effort */ }
            return Results.StatusCode(500);
        }
        catch
        {
            try { await txn.RollbackAsync(ct); } catch { /* best effort */ }
            throw;
        }
    }

    // ── Charge the customer and update the booking status ────────────────────

    private static async Task<IResult> ProcessCharge(
        Npgsql.NpgsqlConnection conn,
        Guid              bookingId,
        Guid              eventId,
        string            customerId,
        int               amountCents,
        PaymentClient     paymentClient,
        CancellationToken ct)
    {
        // The booking_id is used as the payment idempotency key so that retries
        // of a pending booking reuse the same payment attempt rather than charging again.
        var outcome = await paymentClient.ChargeAsync(
            customerId, amountCents, bookingId.ToString(), bookingId.ToString(), ct);

        switch (outcome.Kind)
        {
            case ChargeOutcomeKind.Success:
            {
                var responseBody = JsonSerializer.Serialize(
                    new BookingConfirmedResponse(
                        bookingId.ToString(), eventId.ToString(), customerId, "confirmed"),
                    JsonWebOpts);

                await conn.ExecuteAsync(
                    """
                    UPDATE bookings
                    SET status          = 'confirmed',
                        charge_id       = @chargeId,
                        response_status = 201,
                        response_body   = @body
                    WHERE booking_id = @id
                    """,
                    new { chargeId = outcome.ChargeId, body = responseBody, id = bookingId });

                return CachedResponse(201, responseBody);
            }

            case ChargeOutcomeKind.Declined:
            {
                const string responseBody = """{"error":"payment_declined"}""";
                await conn.ExecuteAsync(
                    """
                    UPDATE bookings
                    SET status          = 'payment_declined',
                        response_status = 402,
                        response_body   = @body
                    WHERE booking_id = @id
                    """,
                    new { body = responseBody, id = bookingId });

                return CachedResponse(402, responseBody);
            }

            case ChargeOutcomeKind.KeyInUse:
                // Payment provider is still processing the first request – tell the client to retry.
                return Results.StatusCode(500);

            default:
                // Network error or unexpected status from the payment provider.
                // Booking stays 'pending' so a retry with the same idempotency key
                // can re-attempt the charge.
                return Results.StatusCode(500);
        }
    }

    private static IResult CachedResponse(int statusCode, string body) =>
        Results.Content(body, "application/json", Encoding.UTF8, statusCode);
}
