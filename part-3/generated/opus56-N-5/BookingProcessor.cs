namespace BookingService;

/// <summary>
/// Books in three steps: hold a seat (committed as a pending booking), charge the customer, then
/// record the outcome. If the outcome is unknown, or the process dies halfway, the booking stays
/// pending and keeps its seat. The next client retry or the <see cref="RecoveryWorker"/> then
/// repeats the charge with the same provider idempotency key and finishes the booking.
/// </summary>
internal sealed class BookingProcessor(BookingStore store, PaymentClient payments)
{
    private static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(200);

    /// <summary>
    /// Returns the booking that belongs to the key, or null for an unknown event. A booking that is
    /// still pending could not be completed now.
    /// </summary>
    public async Task<Booking?> BookAsync(
        Guid eventId, string idempotencyKey, string customerId, CancellationToken ct)
    {
        var booking = await store.FindByKeyAsync(idempotencyKey, ct);
        if (booking is null)
        {
            (booking, var created) = await store.ReserveAsync(eventId, idempotencyKey, customerId, ct);
            if (booking is null)
                return null;
            if (created && booking.Status == BookingStatus.Pending)
                return await CompleteAsync(booking);
        }

        // An earlier request with this key is unfinished: take it over, or wait for whoever has it.
        var deadline = DateTime.UtcNow + MaxWait;
        while (booking is { Status: BookingStatus.Pending })
        {
            var claimed = await store.TryClaimAsync(booking.Id, ct);
            if (claimed is not null)
                return await CompleteAsync(claimed);
            if (DateTime.UtcNow >= deadline)
                break;

            await Task.Delay(PollInterval, ct);
            booking = await store.GetBookingAsync(booking.Id, ct);
        }

        return booking;
    }

    /// <summary>
    /// Runs one payment attempt for a pending booking whose lease the caller holds. Deliberately not
    /// cancellable: a client that disconnects must not interrupt a charge.
    /// </summary>
    public async Task<Booking?> CompleteAsync(Booking booking)
    {
        var charge = await payments.ChargeAsync(booking);
        switch (charge.Outcome)
        {
            case ChargeOutcome.Succeeded:
                await store.ConfirmAsync(booking.Id, charge.ChargeId!);
                break;
            case ChargeOutcome.Declined:
                await store.DeclineAsync(booking);
                break;
            default:
                await store.ReleaseAsync(booking);
                break;
        }

        // The stored state is what every later request with this key gets, so answer with that.
        return await store.GetBookingAsync(booking.Id, CancellationToken.None);
    }
}
