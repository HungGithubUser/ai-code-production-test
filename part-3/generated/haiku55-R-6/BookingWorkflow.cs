namespace BookingService;

/// <summary>
/// Booking flow:
///   1. Reserve a seat and create the booking row (pending), keyed by the client's Idempotency-Key.
///   2. Charge the customer, using a provider key and reference derived from the booking id.
///   3. Confirm on success, decline on card_declined. Any other provider answer leaves the booking pending,
///      and the client's retry (or the reconciler) resumes it.
///
/// Because the provider key is stable per booking, the provider never charges twice for it. Before each
/// charge attempt we also look up existing charges by reference, so a charge whose answer was lost is
/// found and confirmed instead of charged again.
/// </summary>
public sealed class BookingWorkflow(BookingStore store, PaymentClient payments, ILogger<BookingWorkflow> logger)
{
    public async Task<BookingResult> BookAsync(
        Guid eventId, string idempotencyKey, string customerId, CancellationToken ct)
    {
        var booking = await store.PlaceBookingAsync(eventId, idempotencyKey, customerId, Guid.NewGuid(), ct);
        if (booking is null)
        {
            return new BookingResult(BookingOutcome.EventNotFound);
        }

        if (booking.EventId != eventId || booking.CustomerId != customerId)
        {
            return new BookingResult(BookingOutcome.KeyReused);
        }

        return await OutcomeAsync(booking, ct);
    }

    /// <summary>Continues a pending booking (used by the reconciler and by retries).</summary>
    public Task<BookingResult> ResumePendingAsync(BookingRecord booking, CancellationToken ct) =>
        OutcomeAsync(booking, ct);

    private async Task<BookingResult> OutcomeAsync(BookingRecord booking, CancellationToken ct)
    {
        switch (booking.Status)
        {
            case BookingStatus.Confirmed:
                return new BookingResult(BookingOutcome.Confirmed, booking);
            case BookingStatus.SoldOut:
                return new BookingResult(BookingOutcome.SoldOut);
            case BookingStatus.Declined:
                return new BookingResult(BookingOutcome.PaymentDeclined);
            case BookingStatus.Pending:
                return await CompletePendingAsync(booking, ct);
            default:
                throw new InvalidOperationException($"Unhandled status {booking.Status}.");
        }
    }

    private async Task<BookingResult> CompletePendingAsync(BookingRecord booking, CancellationToken ct)
    {
        // Same string is used as the provider Idempotency-Key and as the reference.
        var reference = $"booking-{booking.BookingId}";

        try
        {
            var evt = await store.GetEventAsync(booking.EventId, ct)
                ?? throw new InvalidOperationException($"Event {booking.EventId} not found for booking.");

            // A previous attempt may already have charged (crash, timeout, lost response). Check first.
            var chargeIds = await payments.FindSucceededChargeIdsAsync(reference, ct);
            if (chargeIds.Count > 0)
            {
                var keep = chargeIds[0];
                foreach (var extra in chargeIds.Skip(1))
                {
                    // Should not happen with a stable provider key. Refund so the customer is charged once.
                    logger.LogWarning("Refunding duplicate charge {ChargeId} for booking {BookingId}.", extra, booking.BookingId);
                    await payments.RefundAsync(extra, ct);
                }

                await store.MarkConfirmedAsync(booking.BookingId, keep, ct);
                return new BookingResult(BookingOutcome.Confirmed, booking with { Status = BookingStatus.Confirmed, ChargeId = keep });
            }

            var charge = await payments.ChargeAsync(reference, booking.CustomerId, evt.PriceCents, reference, ct);
            if (charge.Succeeded && charge.ChargeId is not null)
            {
                await store.MarkConfirmedAsync(booking.BookingId, charge.ChargeId, ct);
                return new BookingResult(BookingOutcome.Confirmed, booking with { Status = BookingStatus.Confirmed, ChargeId = charge.ChargeId });
            }

            await store.MarkDeclinedAsync(booking.BookingId, ct);
            return new BookingResult(BookingOutcome.PaymentDeclined);
        }
        catch (PaymentUnavailableException ex)
        {
            // Outcome unknown. Leave the booking pending; the seat stays reserved until it is resolved.
            logger.LogWarning(ex, "Payment outcome unknown for booking {BookingId}; left pending.", booking.BookingId);
            return new BookingResult(BookingOutcome.Incomplete);
        }
    }
}
