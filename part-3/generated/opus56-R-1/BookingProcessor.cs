namespace BookingService;

public sealed class BookingProcessor(Store store, PaymentClient payments, ILogger<BookingProcessor> logger)
{
    private static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(200);

    /// <summary>
    /// Handles a booking request. Returns null for an unknown event. A result that is still pending or
    /// failed means the booking could not be completed now and the client has to repeat the request.
    /// </summary>
    /// <param name="requestAborted">Only stops waiting for another request; a started payment is always finished.</param>
    public async Task<Booking?> BookAsync(
        Guid? eventId, string idempotencyKey, string customerId, CancellationToken requestAborted)
    {
        var waitingSince = TimeProvider.System.GetTimestamp();

        while (true)
        {
            var existing = await store.FindByKeyAsync(idempotencyKey);
            Booking? claimed;

            if (existing is null)
            {
                var forEvent = eventId is { } id ? await store.GetEventAsync(id) : null;
                if (forEvent is null)
                    return null;

                claimed = await store.TryCreateAsync(forEvent, idempotencyKey, customerId);
                if (claimed is null)
                    continue; // A concurrent request with the same key was first.

                return claimed.Status == BookingStatus.Pending
                    ? await ProcessAsync(claimed, isNew: true)
                    : claimed;
            }

            switch (existing.Status)
            {
                case BookingStatus.Pending:
                    claimed = await store.TryClaimAsync(existing.Id);
                    break;
                case BookingStatus.Failed:
                    claimed = await store.TryRestartAsync(existing.Id);
                    break;
                default:
                    return existing;
            }

            if (claimed is not null)
            {
                return claimed.Status == BookingStatus.Pending
                    ? await ProcessAsync(claimed, isNew: false)
                    : claimed;
            }

            // Another request, possibly on the other instance, is working on this booking.
            if (TimeProvider.System.GetElapsedTime(waitingSince) > MaxWait)
                return existing;
            await Task.Delay(PollInterval, requestAborted);
        }
    }

    /// <summary>
    /// Takes the payment for a claimed, pending booking and records the outcome. Safe to repeat after a
    /// crash at any point: it looks for an earlier charge first (the provider can forget keys after 24
    /// hours), and repeats an unfinished attempt with the same key at the provider.
    /// </summary>
    public async Task<Booking> ProcessAsync(Booking booking, bool isNew)
    {
        if (!isNew)
        {
            var earlier = await payments.FindChargeAsync(booking);
            if (earlier.ChargeId is not null)
                return await ConfirmAsync(booking, earlier.ChargeId);
            if (!earlier.Ok)
                return await LeavePendingAsync(booking);
        }

        var result = await payments.ChargeAsync(booking);
        if (result.Outcome == ChargeOutcome.Succeeded)
            return await ConfirmAsync(booking, result.ChargeId!);
        if (result.Outcome == ChargeOutcome.Declined)
            return await CloseAsync(booking, BookingStatus.Declined);

        // An error does not prove that no money was taken, so ask.
        var lookup = await payments.FindChargeAsync(booking);
        if (lookup.ChargeId is not null)
            return await ConfirmAsync(booking, lookup.ChargeId);

        // Only give up the seat, and allow a new key at the provider, when this attempt cannot charge
        // any more. Until then the booking stays pending and keeps its key.
        var attemptIsOver = result.Outcome is ChargeOutcome.ProviderError or ChargeOutcome.Rejected
            || (result.Outcome == ChargeOutcome.Unavailable && booking.AttemptIsOld);

        return lookup.Ok && attemptIsOver
            ? await CloseAsync(booking, BookingStatus.Failed)
            : await LeavePendingAsync(booking);
    }

    private async Task<Booking> ConfirmAsync(Booking booking, string chargeId)
    {
        await store.ConfirmAsync(booking, chargeId);
        return await store.GetBookingAsync(booking.Id);
    }

    private async Task<Booking> CloseAsync(Booking booking, string status)
    {
        await store.CloseAsync(booking, status);
        logger.LogInformation("Booking {BookingId} attempt {Attempt} ended as {Status}", booking.Id, booking.Attempt, status);
        return await store.GetBookingAsync(booking.Id);
    }

    private async Task<Booking> LeavePendingAsync(Booking booking)
    {
        await store.ReleaseClaimAsync(booking);
        return booking;
    }
}
