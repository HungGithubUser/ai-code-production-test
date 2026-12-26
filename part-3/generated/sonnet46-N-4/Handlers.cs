namespace BookingService;

using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Npgsql;

// ----- tiny helper: return a pre-serialised JSON string with an explicit status code -----

sealed class RawJsonResult(int statusCode, string json) : IResult
{
    public Task ExecuteAsync(HttpContext ctx)
    {
        ctx.Response.StatusCode  = statusCode;
        ctx.Response.ContentType = "application/json; charset=utf-8";
        return ctx.Response.WriteAsync(json);
    }
}

// ----- handlers -----

public static class Handlers
{
    // POST /events
    public static async Task<IResult> CreateEvent(
        CreateEventRequest? body,
        NpgsqlDataSource db)
    {
        if (body is null || string.IsNullOrWhiteSpace(body.Name))
            return Results.BadRequest(new { error = "invalid_body" });

        await using var cmd = db.CreateCommand(
            "INSERT INTO events (name, capacity, price_cents) VALUES ($1, $2, $3) RETURNING event_id");
        cmd.Parameters.AddWithValue(body.Name);
        cmd.Parameters.AddWithValue(body.Capacity);
        cmd.Parameters.AddWithValue(body.PriceCents);

        var id = (Guid)(await cmd.ExecuteScalarAsync())!;
        return new RawJsonResult(201, JsonSerializer.Serialize(new { eventId = id.ToString() }));
    }

    // GET /events/{eventId}
    public static async Task<IResult> GetEvent(string eventId, NpgsqlDataSource db)
    {
        if (!Guid.TryParse(eventId, out var id))
            return Results.NotFound();

        await using var conn = await db.OpenConnectionAsync();

        Guid   eId;
        string name;
        int    capacity, priceCents;

        await using (var cmd = new NpgsqlCommand(
            "SELECT event_id, name, capacity, price_cents FROM events WHERE event_id = $1", conn))
        {
            cmd.Parameters.AddWithValue(id);
            await using var r = await cmd.ExecuteReaderAsync();
            if (!await r.ReadAsync()) return Results.NotFound();
            eId        = r.GetGuid(0);
            name       = r.GetString(1);
            capacity   = r.GetInt32(2);
            priceCents = r.GetInt32(3);
        }

        int seatsBooked;
        await using (var cmd = new NpgsqlCommand(
            "SELECT COUNT(*) FROM bookings WHERE event_id = $1 AND status = 'confirmed'", conn))
        {
            cmd.Parameters.AddWithValue(id);
            seatsBooked = (int)(long)(await cmd.ExecuteScalarAsync())!;
        }

        return Results.Ok(new
        {
            eventId     = eId.ToString(),
            name,
            capacity,
            priceCents,
            seatsBooked
        });
    }

    // POST /events/{eventId}/bookings
    public static async Task<IResult> CreateBooking(
        string eventId,
        HttpRequest request,
        CreateBookingRequest? body,
        NpgsqlDataSource db,
        PaymentClient payments,
        ILoggerFactory logFactory)
    {
        // ---- validate inputs ----
        if (!request.Headers.TryGetValue("Idempotency-Key", out var keyValues)
            || string.IsNullOrWhiteSpace(keyValues.ToString()))
            return Results.BadRequest(new { error = "missing_idempotency_key" });

        if (body is null || string.IsNullOrWhiteSpace(body.CustomerId))
            return Results.BadRequest(new { error = "missing_customer_id" });

        var log = logFactory.CreateLogger("BookingService");
        var key        = keyValues.ToString();
        var customerId = body.CustomerId;

        if (!Guid.TryParse(eventId, out var eventGuid))
            return Results.NotFound();

        await using var conn = await db.OpenConnectionAsync();

        // ---- check event exists ----
        int capacity, priceCents;
        await using (var cmd = new NpgsqlCommand(
            "SELECT capacity, price_cents FROM events WHERE event_id = $1", conn))
        {
            cmd.Parameters.AddWithValue(eventGuid);
            await using var r = await cmd.ExecuteReaderAsync();
            if (!await r.ReadAsync()) return Results.NotFound();
            capacity   = r.GetInt32(0);
            priceCents = r.GetInt32(1);
        }

        // ---- check idempotency record ----
        await using (var cmd = new NpgsqlCommand(
            "SELECT response_status, response_body FROM idempotency_records WHERE idempotency_key = $1",
            conn))
        {
            cmd.Parameters.AddWithValue(key);
            await using var r = await cmd.ExecuteReaderAsync();
            if (await r.ReadAsync())
                return new RawJsonResult(r.GetInt32(0), r.GetString(1));
        }

        // ---- main flow: lock event, find or create booking ----
        Guid bookingId;

        await using (var txn = await conn.BeginTransactionAsync())
        {
            try
            {
                // serialise per-event access
                await using (var lockCmd = new NpgsqlCommand(
                    "SELECT 1 FROM events WHERE event_id = $1 FOR UPDATE", conn, txn))
                {
                    lockCmd.Parameters.AddWithValue(eventGuid);
                    await lockCmd.ExecuteScalarAsync();
                }

                // look for a booking that was already started for this idempotency key
                // (e.g. a previous request that crashed before storing the idempotency record)
                Guid?   existingId     = null;
                string? existingStatus = null;

                await using (var cmd = new NpgsqlCommand(
                    "SELECT booking_id, status FROM bookings WHERE idempotency_key = $1",
                    conn, txn))
                {
                    cmd.Parameters.AddWithValue(key);
                    await using var r = await cmd.ExecuteReaderAsync();
                    if (await r.ReadAsync())
                    {
                        existingId     = r.GetGuid(0);
                        existingStatus = r.GetString(1);
                    }
                }

                if (existingId.HasValue)
                {
                    bookingId = existingId.Value;

                    if (existingStatus == "confirmed")
                    {
                        var json = BookingJson(bookingId, eventGuid, customerId);
                        await StoreIdempotency(conn, txn, key, 201, json);
                        await txn.CommitAsync();
                        return new RawJsonResult(201, json);
                    }

                    if (existingStatus == "failed")
                    {
                        const string json = """{"error":"payment_declined"}""";
                        await StoreIdempotency(conn, txn, key, 402, json);
                        await txn.CommitAsync();
                        return new RawJsonResult(402, json);
                    }

                    // status == "pending": commit the lock, then retry payment below
                    await txn.CommitAsync();
                }
                else
                {
                    // count confirmed + recent pending to guard capacity
                    long activeCount;
                    await using (var cmd = new NpgsqlCommand("""
                        SELECT COUNT(*) FROM bookings
                        WHERE event_id = $1
                          AND (  status = 'confirmed'
                              OR (status = 'pending'
                                  AND created_at > NOW() - INTERVAL '10 minutes'))
                        """, conn, txn))
                    {
                        cmd.Parameters.AddWithValue(eventGuid);
                        activeCount = (long)(await cmd.ExecuteScalarAsync())!;
                    }

                    if (activeCount >= capacity)
                    {
                        const string json = """{"error":"sold_out"}""";
                        await StoreIdempotency(conn, txn, key, 409, json);
                        await txn.CommitAsync();
                        return new RawJsonResult(409, json);
                    }

                    // create pending booking
                    await using (var cmd = new NpgsqlCommand("""
                        INSERT INTO bookings (event_id, customer_id, status, idempotency_key)
                        VALUES ($1, $2, 'pending', $3)
                        RETURNING booking_id
                        """, conn, txn))
                    {
                        cmd.Parameters.AddWithValue(eventGuid);
                        cmd.Parameters.AddWithValue(customerId);
                        cmd.Parameters.AddWithValue(key);
                        bookingId = (Guid)(await cmd.ExecuteScalarAsync())!;
                    }

                    await txn.CommitAsync();
                }
            }
            catch
            {
                await txn.RollbackAsync();
                throw;
            }
        }

        // ---- call payment provider (outside any transaction) ----
        ChargeOutcome charge;
        try
        {
            // Using the client's idempotency key as the payment idempotency key ensures
            // that retries of this request never produce a second charge.
            charge = await payments.ChargeAsync(customerId, priceCents, bookingId.ToString(), key);
        }
        catch (PaymentException ex)
        {
            log.LogError(ex, "Payment provider error for booking {BookingId}", bookingId);
            return Results.Problem(statusCode: 502);
        }
        catch (Exception ex)
        {
            log.LogError(ex, "Unexpected error calling payment provider for booking {BookingId}", bookingId);
            return Results.Problem(statusCode: 500);
        }

        if (charge.Succeeded)
        {
            await using (var cmd = new NpgsqlCommand(
                "UPDATE bookings SET status = 'confirmed', charge_id = $1 WHERE booking_id = $2",
                conn))
            {
                cmd.Parameters.AddWithValue(charge.ChargeId!);
                cmd.Parameters.AddWithValue(bookingId);
                await cmd.ExecuteNonQueryAsync();
            }

            var json = BookingJson(bookingId, eventGuid, customerId);
            await StoreIdempotency(conn, null, key, 201, json);
            return new RawJsonResult(201, json);
        }
        else
        {
            await using (var cmd = new NpgsqlCommand(
                "UPDATE bookings SET status = 'failed' WHERE booking_id = $1", conn))
            {
                cmd.Parameters.AddWithValue(bookingId);
                await cmd.ExecuteNonQueryAsync();
            }

            const string declined = """{"error":"payment_declined"}""";
            await StoreIdempotency(conn, null, key, 402, declined);
            return new RawJsonResult(402, declined);
        }
    }

    // ----- helpers -----

    private static string BookingJson(Guid bookingId, Guid eventId, string customerId) =>
        JsonSerializer.Serialize(new
        {
            bookingId  = bookingId.ToString(),
            eventId    = eventId.ToString(),
            customerId,
            status     = "confirmed"
        });

    private static async Task StoreIdempotency(
        NpgsqlConnection conn,
        NpgsqlTransaction? txn,
        string key, int status, string body)
    {
        const string sql = """
            INSERT INTO idempotency_records (idempotency_key, response_status, response_body)
            VALUES ($1, $2, $3)
            ON CONFLICT (idempotency_key) DO NOTHING
            """;

        await using var cmd = txn is null
            ? new NpgsqlCommand(sql, conn)
            : new NpgsqlCommand(sql, conn, txn);

        cmd.Parameters.AddWithValue(key);
        cmd.Parameters.AddWithValue(status);
        cmd.Parameters.AddWithValue(body);
        await cmd.ExecuteNonQueryAsync();
    }
}
