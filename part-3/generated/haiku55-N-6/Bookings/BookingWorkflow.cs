using BookingService.Payments;
using Microsoft.Extensions.Options;
using Npgsql;

namespace BookingService.Bookings;

/// <summary>
/// The booking state machine. Each request runs in three steps:
///
/// 1. Reserve: under the event lock, take a seat by writing a "reserved" row (or a final
///    "sold_out" / existing-result row for a repeated key). The row also stores the key.
/// 2. Pay: ask the provider whether a charge already exists for this booking (reference =
///    booking id). If not, charge with the booking id as the provider Idempotency-Key.
/// 3. Confirm: under the event lock, mark the booking "confirmed" if a seat is still counted
///    as free. If not, refund the charge and mark it "sold_out".
///
/// Unclear outcomes (timeouts, 5xx) leave the booking "reserved". A retry with the same key
/// resumes at step 2. The reconciler resolves bookings that nobody retries.
/// </summary>
public sealed class BookingWorkflow(
    NpgsqlDataSource dataSource,
    BookingStore store,
    PaymentClient payments,
    IOptions<BookingOptions> options,
    ILogger<BookingWorkflow> logger)
{
    public async Task<BookingResult> BookAsync(Guid eventId, string idempotencyKey, string customerId, CancellationToken ct)
    {
        BookingResult reserved;
        try
        {
            reserved = await ReserveAsync(eventId, idempotencyKey, customerId, ct);
        }
        catch (Npgsql.PostgresException ex) when (ex.SqlState == "23505")
        {
            // The same key was inserted by a concurrent request for another event. Its row is
            // now committed, so the retry returns that result (or a key mismatch).
            reserved = await ReserveAsync(eventId, idempotencyKey, customerId, ct);
        }

        return reserved.Outcome == BookingOutcome.Pending
            ? await CompletePaymentAsync(reserved.Booking!, ct)
            : reserved;
    }

    /// <summary>Re-checks bookings that were reserved for too long and nobody retried.</summary>
    public async Task ReconcileAsync(CancellationToken ct)
    {
        var staleSeconds = options.Value.StaleAfterSeconds;
        var candidates = await store.FindStaleAsync(staleSeconds, 50, ct);

        foreach (var booking in candidates)
        {
            try
            {
                await ResolveStaleAsync(booking, staleSeconds, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Could not resolve booking {BookingId}; will retry.", booking.Id);
            }
        }
    }

    // ----- Step 1: reserve -----

    private async Task<BookingResult> ReserveAsync(Guid eventId, string key, string customerId, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        var ev = await store.LockEventAsync(tx, eventId, ct);
        if (ev is null)
        {
            return new BookingResult(BookingOutcome.EventNotFound, null);
        }

        var existing = await store.FindByKeyForUpdateAsync(tx, key, ct);
        if (existing is null)
        {
            var seatFree = await HasFreeSeatAsync(tx, ev, eventId, Guid.Empty, ct);
            var fresh = new BookingRecord(
                Guid.NewGuid(), eventId, customerId, key,
                seatFree ? BookingStatus.Reserved : BookingStatus.SoldOut,
                null, ev.PriceCents, ev.Capacity);

            await store.InsertAsync(tx, fresh, ct);
            await tx.CommitAsync(ct);
            return ForStatus(fresh);
        }

        if (existing.EventId != eventId || existing.CustomerId != customerId)
        {
            return new BookingResult(BookingOutcome.KeyMismatch, null);
        }

        if (existing.Status == BookingStatus.Abandoned && existing.ChargeId is null)
        {
            // The earlier attempt was released without a charge. Take a seat again if one is free.
            var seatFree = await HasFreeSeatAsync(tx, ev, eventId, existing.Id, ct);
            existing = existing with
            {
                Status = seatFree ? BookingStatus.Reserved : BookingStatus.SoldOut,
            };
            await store.SetStatusAsync(tx, existing.Id, existing.Status, ct);
        }
        else if (existing.Status == BookingStatus.Abandoned)
        {
            // Charged but never confirmed. Hold the seat again; step 2 confirms or refunds.
            existing = existing with { Status = BookingStatus.Reserved };
            await store.SetStatusAsync(tx, existing.Id, existing.Status, ct);
        }

        await tx.CommitAsync(ct);
        return ForStatus(existing);
    }

    private static BookingResult ForStatus(BookingRecord booking) => booking.Status switch
    {
        BookingStatus.Confirmed => new BookingResult(BookingOutcome.Confirmed, booking),
        BookingStatus.Declined => new BookingResult(BookingOutcome.Declined, booking),
        BookingStatus.SoldOut => new BookingResult(BookingOutcome.SoldOut, booking),
        _ => new BookingResult(BookingOutcome.Pending, booking),
    };

    private async Task<bool> HasFreeSeatAsync(
        NpgsqlTransaction tx, EventRow ev, Guid eventId, Guid excludingBookingId, CancellationToken ct) =>
        await store.CountHeldSeatsAsync(tx, eventId, excludingBookingId, ct) < ev.Capacity;

    // ----- Step 2: pay -----

    private async Task<BookingResult> CompletePaymentAsync(BookingRecord booking, CancellationToken ct)
    {
        await store.TouchAsync(booking.Id, ct);

        // An earlier attempt may already have charged this booking (for example, its response was lost).
        var lookup = await payments.FindChargesAsync(booking.Id.ToString(), ct);
        if (lookup.SucceededChargeId is null && lookup.Refunded)
        {
            await store.MarkSoldOutAsync(booking.Id, ct);
            return new BookingResult(BookingOutcome.SoldOut, booking);
        }

        var chargeId = lookup.SucceededChargeId;
        if (chargeId is null)
        {
            try
            {
                // Reference and provider idempotency key are both the booking id.
                chargeId = await payments.CreateChargeAsync(
                    booking.CustomerId,
                    booking.PriceCents,
                    booking.Id.ToString(),
                    booking.Id.ToString(),
                    ct);
            }
            catch (PaymentDeclinedException)
            {
                await store.MarkDeclinedAsync(booking.Id, ct);
                return new BookingResult(BookingOutcome.Declined, booking);
            }
        }

        return await ConfirmOrRefundAsync(booking, chargeId, ct);
    }

    // ----- Step 3: confirm -----

    private async Task<BookingResult> ConfirmOrRefundAsync(BookingRecord booking, string chargeId, CancellationToken ct)
    {
        if (await TryConfirmAsync(booking, chargeId, ct))
        {
            return new BookingResult(BookingOutcome.Confirmed, booking);
        }

        await RefundAndReleaseAsync(booking.Id, chargeId, ct);
        return new BookingResult(BookingOutcome.SoldOut, booking);
    }

    /// <summary>Confirms the booking if its seat still fits under capacity. Returns false if it does not.</summary>
    private async Task<bool> TryConfirmAsync(BookingRecord booking, string chargeId, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        var ev = await store.LockEventAsync(tx, booking.EventId, ct);
        var current = await store.FindByIdForUpdateAsync(tx, booking.Id, ct);
        if (ev is null || current is null)
        {
            return false;
        }

        if (current.Status == BookingStatus.Confirmed)
        {
            return true;
        }

        if (current.Status is not (BookingStatus.Reserved or BookingStatus.Abandoned))
        {
            return false;
        }

        if (!await HasFreeSeatAsync(tx, ev, booking.EventId, booking.Id, ct))
        {
            return false;
        }

        await store.SetConfirmedAsync(tx, booking.Id, chargeId, ct);
        await tx.CommitAsync(ct);
        return true;
    }

    /// <summary>Refunds a charge that has no seat. The charge is recorded first so a failed refund is retried.</summary>
    private async Task RefundAndReleaseAsync(Guid bookingId, string chargeId, CancellationToken ct)
    {
        await store.MarkPendingRefundAsync(bookingId, chargeId, ct);
        await payments.RefundAsync(chargeId, ct);
        await store.MarkSoldOutAsync(bookingId, ct);
    }

    // ----- Reconciliation -----

    private async Task ResolveStaleAsync(BookingRecord booking, int staleSeconds, CancellationToken ct)
    {
        var lookup = await payments.FindChargesAsync(booking.Id.ToString(), ct);

        if (lookup.SucceededChargeId is { } chargeId)
        {
            if (!await TryConfirmAsync(booking, chargeId, ct))
            {
                await RefundAndReleaseAsync(booking.Id, chargeId, ct);
            }

            return;
        }

        if (lookup.Refunded)
        {
            await store.MarkSoldOutAsync(booking.Id, ct);
            return;
        }

        // No charge exists. Release the seat, unless the booking was touched in the meantime.
        await store.AbandonIfStaleAsync(booking.Id, staleSeconds, ct);
    }
}
