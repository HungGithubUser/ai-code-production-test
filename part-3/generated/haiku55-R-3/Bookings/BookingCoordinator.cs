using BookingService.Payments;
using Npgsql;

namespace BookingService.Bookings;

public enum BookingOutcome
{
    Confirmed,
    SoldOut,
    PaymentDeclined,
    EventNotFound,
    KeyMismatch,
    /// Could not be completed now. The client may retry with the same key.
    Unavailable,
    /// Internal only: a seat is reserved and the caller must now charge.
    PaymentPending,
}

public sealed record BookingRecord(
    Guid BookingId,
    Guid EventId,
    string CustomerId,
    int AmountCents,
    string Status,
    string? ChargeId);

public sealed record BookingResult(BookingOutcome Outcome, BookingRecord? Booking = null);

/// <summary>
/// Seat reservation and payment flow.
///
/// 1. Reserve: under a row lock on the event, check the idempotency key, count seats held by
///    pending + confirmed bookings, and insert a 'pending' booking (or 'sold_out'). Commit.
/// 2. Charge: ask the provider to charge once, with the booking id as the provider idempotency key
///    and "booking-{id}" as the reference. Nothing is held open during this HTTP call.
/// 3. Record: 'confirmed' on success, 'declined' on decline. Unknown outcomes leave the booking
///    'pending' with a lease. The sweeper resumes it later and finds any charge by reference.
///
/// A booking is only ever charged while it holds a seat, so a customer is never charged for a seat
/// that was not reserved.
/// </summary>
public sealed class BookingCoordinator(NpgsqlDataSource db, PaymentClient payments, ILogger<BookingCoordinator> log)
{
    public static string ReferenceFor(Guid bookingId) => $"booking-{bookingId:D}";

    public async Task<BookingResult> CreateAsync(Guid eventId, string customerId, string idempotencyKey, CancellationToken ct)
    {
        BookingResult reserved;
        try
        {
            reserved = await ReserveAsync(eventId, customerId, idempotencyKey, ct);
        }
        catch (PostgresException ex) when (ex.SqlState == "23505")
        {
            // The same key is being inserted concurrently for another event.
            log.LogWarning("Concurrent insert for an idempotency key collided; client should retry.");
            return new BookingResult(BookingOutcome.Unavailable);
        }

        return reserved.Outcome == BookingOutcome.PaymentPending
            ? await CompleteAsync(reserved.Booking!, ct)
            : reserved;
    }

    /// <summary>Called by the sweeper for a pending booking whose lease has expired.</summary>
    public async Task ResumePendingAsync(Guid bookingId, CancellationToken ct)
    {
        await using var conn = await db.OpenConnectionAsync(ct);
        var booking = await TryClaimPendingAsync(bookingId, conn, null, ct);
        if (booking is not null)
            await CompleteAsync(booking, ct);
    }

    public async Task<List<Guid>> ListStalePendingAsync(CancellationToken ct)
    {
        await using var conn = await db.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand("""
            SELECT booking_id
              FROM bookings
             WHERE status = 'pending'
               AND (lease_until IS NULL OR lease_until < now())
             ORDER BY created_at
             LIMIT 50
            """, conn);

        var ids = new List<Guid>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            ids.Add(reader.GetGuid(0));
        return ids;
    }

    private async Task<BookingResult> ReserveAsync(Guid eventId, string customerId, string key, CancellationToken ct)
    {
        await using var conn = await db.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        // Lock the event row. All seat and key decisions for this event, on both instances, queue behind this lock.
        int capacity;
        int priceCents;
        await using (var lockCmd = new NpgsqlCommand(
            "SELECT capacity, price_cents FROM events WHERE event_id = @event FOR UPDATE", conn, tx))
        {
            lockCmd.Parameters.AddWithValue("event", eventId);
            await using var reader = await lockCmd.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct))
                return new BookingResult(BookingOutcome.EventNotFound);
            capacity = reader.GetInt32(0);
            priceCents = reader.GetInt32(1);
        }

        // Same key seen before: return the first request's result.
        var existing = await FindByKeyAsync(conn, tx, key, ct);
        if (existing is not null)
        {
            if (existing.EventId != eventId || existing.CustomerId != customerId)
                return new BookingResult(BookingOutcome.KeyMismatch);

            switch (existing.Status)
            {
                case "confirmed":
                    return new BookingResult(BookingOutcome.Confirmed, existing);
                case "declined":
                    return new BookingResult(BookingOutcome.PaymentDeclined);
                case "sold_out":
                    return new BookingResult(BookingOutcome.SoldOut);
                case "pending":
                    // Another request or the sweeper may be talking to the provider now. Take over only if its lease has expired.
                    var claimed = await TryClaimPendingAsync(existing.BookingId, conn, tx, ct);
                    await tx.CommitAsync(ct);
                    return claimed is null
                        ? new BookingResult(BookingOutcome.Unavailable)
                        : new BookingResult(BookingOutcome.PaymentPending, claimed);
                default:
                    throw new InvalidOperationException($"Unexpected booking status '{existing.Status}'.");
            }
        }

        // New key: check for a free seat. Pending bookings count, so confirmed bookings can never exceed capacity.
        int holding;
        await using (var countCmd = new NpgsqlCommand(
            "SELECT count(*)::int FROM bookings WHERE event_id = @event AND status IN ('pending', 'confirmed')", conn, tx))
        {
            countCmd.Parameters.AddWithValue("event", eventId);
            holding = Convert.ToInt32(await countCmd.ExecuteScalarAsync(ct));
        }

        var soldOut = holding >= capacity;
        var booking = new BookingRecord(
            Guid.NewGuid(), eventId, customerId, priceCents,
            soldOut ? "sold_out" : "pending",
            null);

        // The lease is only set for a pending booking, because the caller owns it until it finishes the charge.
        var leaseSql = soldOut ? "NULL" : "now() + interval '30 seconds'";
        await using (var insert = new NpgsqlCommand(
            $"""
            INSERT INTO bookings (booking_id, event_id, customer_id, amount_cents, idempotency_key, status, lease_until)
            VALUES (@id, @event, @customer, @amount, @key, @status, {leaseSql})
            """, conn, tx))
        {
            insert.Parameters.AddWithValue("id", booking.BookingId);
            insert.Parameters.AddWithValue("event", eventId);
            insert.Parameters.AddWithValue("customer", customerId);
            insert.Parameters.AddWithValue("amount", priceCents);
            insert.Parameters.AddWithValue("key", key);
            insert.Parameters.AddWithValue("status", booking.Status);
            await insert.ExecuteNonQueryAsync(ct);
        }

        await tx.CommitAsync(ct);

        return soldOut
            ? new BookingResult(BookingOutcome.SoldOut)
            : new BookingResult(BookingOutcome.PaymentPending, booking);
    }

    /// <summary>Charges a pending booking and records the result. Used by the request and by the sweeper.</summary>
    private async Task<BookingResult> CompleteAsync(BookingRecord booking, CancellationToken ct)
    {
        ChargeOutcome charge;
        try
        {
            charge = await payments.ChargeOnceAsync(
                booking.BookingId.ToString("D"),
                booking.CustomerId,
                booking.AmountCents,
                ReferenceFor(booking.BookingId),
                ct);
        }
        catch (PaymentUnavailableException ex)
        {
            log.LogWarning(ex, "Payment for booking {BookingId} is unresolved; it stays pending and will be retried.", booking.BookingId);
            await BackOffAsync(booking.BookingId, ct);
            return new BookingResult(BookingOutcome.Unavailable);
        }

        try
        {
            if (charge.Kind == ChargeResultKind.Succeeded)
            {
                await SetFinalStatusAsync(booking.BookingId, "confirmed", charge.ChargeId, ct);
                return new BookingResult(BookingOutcome.Confirmed, booking with { Status = "confirmed", ChargeId = charge.ChargeId });
            }

            await SetFinalStatusAsync(booking.BookingId, "declined", null, ct);
            return new BookingResult(BookingOutcome.PaymentDeclined);
        }
        catch (NpgsqlException ex)
        {
            // The charge may have succeeded but the database write failed. The booking stays pending,
            // and the sweeper will find the charge by reference and confirm it.
            log.LogError(ex, "Could not record the payment result for booking {BookingId}; it stays pending.", booking.BookingId);
            return new BookingResult(BookingOutcome.Unavailable);
        }
    }

    private static async Task<BookingRecord?> TryClaimPendingAsync(Guid bookingId, NpgsqlConnection conn, NpgsqlTransaction? tx, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("""
            UPDATE bookings
               SET lease_until = now() + interval '30 seconds',
                   updated_at = now()
             WHERE booking_id = @id
               AND status = 'pending'
               AND (lease_until IS NULL OR lease_until < now())
            RETURNING booking_id, event_id, customer_id, amount_cents, status, charge_id
            """, conn, tx);
        cmd.Parameters.AddWithValue("id", bookingId);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
            return null;
        return ReadRecord(reader);
    }

    private static async Task<BookingRecord?> FindByKeyAsync(NpgsqlConnection conn, NpgsqlTransaction tx, string key, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand(
            "SELECT booking_id, event_id, customer_id, amount_cents, status, charge_id FROM bookings WHERE idempotency_key = @key",
            conn, tx);
        cmd.Parameters.AddWithValue("key", key);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
            return null;
        return ReadRecord(reader);
    }

    private async Task SetFinalStatusAsync(Guid bookingId, string status, string? chargeId, CancellationToken ct)
    {
        await using var conn = await db.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand("""
            UPDATE bookings
               SET status = @status,
                   charge_id = @charge,
                   lease_until = NULL,
                   updated_at = now()
             WHERE booking_id = @id
               AND status = 'pending'
            """, conn);
        cmd.Parameters.AddWithValue("id", bookingId);
        cmd.Parameters.AddWithValue("status", status);
        cmd.Parameters.AddWithValue("charge", (object?)chargeId ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private async Task BackOffAsync(Guid bookingId, CancellationToken ct)
    {
        await using var conn = await db.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand("""
            UPDATE bookings
               SET lease_until = now() + interval '5 seconds',
                   updated_at = now()
             WHERE booking_id = @id
               AND status = 'pending'
            """, conn);
        cmd.Parameters.AddWithValue("id", bookingId);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static BookingRecord ReadRecord(NpgsqlDataReader reader) => new(
        reader.GetGuid(0),
        reader.GetGuid(1),
        reader.GetString(2),
        reader.GetInt32(3),
        reader.GetString(4),
        reader.IsDBNull(5) ? null : reader.GetString(5));
}
