namespace BookingService;

/// <summary>Drives a pending booking to "confirmed" or "declined".</summary>
public sealed class BookingProcessor(BookingStore store, PaymentClient payments, ILogger<BookingProcessor> logger)
{
    /// <summary>Kept well below the lease duration in <see cref="BookingStore"/>.</summary>
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);

    /// <param name="booking">A pending booking whose lease the caller holds.</param>
    /// <param name="leaseToken">The token of that lease; it is released on return.</param>
    /// <param name="isNew">True only if no charge can have been sent for this booking yet.</param>
    /// <returns>The booking as stored afterwards. It is still pending if the outcome is unknown.</returns>
    public async Task<Booking> ProcessAsync(Booking booking, Guid leaseToken, bool isNew)
    {
        // Deliberately not tied to the HTTP request: a client hanging up must not stop a payment halfway.
        using var deadline = new CancellationTokenSource(Deadline);
        try
        {
            await SettleAsync(booking, leaseToken, isNew, deadline.Token);
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Booking {BookingId} could not be completed; it stays pending", booking.Id);
        }
        finally
        {
            try
            {
                await store.ReleaseAsync(booking.Id, leaseToken);
            }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "Lease on booking {BookingId} will expire by itself", booking.Id);
            }
        }

        return (await store.FindByKeyAsync(booking.IdempotencyKey))!;
    }

    private async Task SettleAsync(Booking booking, Guid leaseToken, bool isNew, CancellationToken cancellationToken)
    {
        // An earlier try may have taken the money without us learning about it. Asking first also
        // covers a provider key that has expired, where sending it again would charge again.
        if (!isNew && await ConfirmIfChargedAsync(booking, cancellationToken))
            return;

        var outcome = await payments.ChargeAsync(booking, cancellationToken);

        // A repeat with the same key tells a passing failure apart from a saved one: a request
        // that is still running answers 409, and a finished one replays its saved answer.
        if (outcome == ChargeOutcome.ServerError)
            outcome = await payments.ChargeAsync(booking, cancellationToken);

        switch (outcome)
        {
            case ChargeOutcome.Succeeded:
                await store.SettleAsync(booking.Id, BookingState.Confirmed);
                break;
            case ChargeOutcome.Declined:
                await store.SettleAsync(booking.Id, BookingState.Declined);
                break;
            case ChargeOutcome.ServerError:
                // This key will most likely answer 5xx for as long as the provider keeps it. Only
                // once the provider confirms that no money was taken is a new key safe.
                if (!await ConfirmIfChargedAsync(booking, cancellationToken))
                    await store.NextPaymentAttemptAsync(booking.Id, leaseToken);
                break;
        }
    }

    private async Task<bool> ConfirmIfChargedAsync(Booking booking, CancellationToken cancellationToken)
    {
        var charges = await payments.FindSucceededChargesAsync(booking.Id, cancellationToken);
        if (charges.Count == 0)
            return false;

        foreach (var duplicate in charges.Skip(1))
        {
            logger.LogError("Refunding duplicate charge {ChargeId} of booking {BookingId}",
                duplicate.ChargeId, booking.Id);
            await payments.RefundAsync(duplicate.ChargeId, cancellationToken);
        }

        await store.SettleAsync(booking.Id, BookingState.Confirmed);
        return true;
    }
}
