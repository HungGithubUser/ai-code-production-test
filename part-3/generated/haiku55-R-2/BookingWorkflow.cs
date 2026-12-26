namespace BookingService;

/// <summary>
/// Books a seat and takes payment. Safe to call repeatedly for the same Idempotency-Key.
/// </summary>
public sealed class BookingWorkflow(BookingRepository repository, PaymentClient payments)
{
    /// <summary>
    /// Returns the booking outcome for the key, or null if the event does not exist.
    /// Throws PaymentUnavailableException when the payment outcome is still unknown.
    /// </summary>
    public async Task<BookingRecord?> BookAsync(string eventId, string idempotencyKey, string customerId, CancellationToken ct)
    {
        var booking = await repository.ReserveAsync(eventId, idempotencyKey, customerId, ct);
        if (booking is null || booking.State != BookingStates.Reserved)
            return booking;

        return await CompletePaymentAsync(booking, ct);
    }

    /// <summary>
    /// Resolves the payment of a reserved booking and records the result.
    /// </summary>
    public async Task<BookingRecord> CompletePaymentAsync(BookingRecord booking, CancellationToken ct)
    {
        // 1. If a charge already exists for this booking (an earlier attempt succeeded but its answer was lost,
        //    or the provider forgot its idempotency key), do not charge again.
        var chargeId = await payments.FindSucceededChargeIdAsync(booking.BookingId, ct);

        if (chargeId is null)
        {
            // 2. The provider key is derived from the booking, so every attempt for this booking
            //    reuses the same key and the provider never takes money twice.
            var result = await payments.ChargeAsync(
                "booking-" + booking.BookingId,
                booking.CustomerId,
                booking.PriceCents,
                booking.BookingId,
                ct);

            if (result.Kind == ChargeResultKind.Declined)
            {
                // No money taken; the seat is released because 'declined' does not count as held.
                await repository.MarkDeclinedAsync(booking.IdempotencyKey, ct);
                return booking with { State = BookingStates.Declined };
            }

            chargeId = result.ChargeId;
        }

        await repository.MarkConfirmedAsync(booking.IdempotencyKey, chargeId!, ct);
        return booking with { State = BookingStates.Confirmed, ChargeId = chargeId };
    }
}
