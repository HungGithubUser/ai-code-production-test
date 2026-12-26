namespace BookingService;

/// <summary>
/// Takes a booking from "seat reserved" to its result. The reservation is committed before the provider is
/// called, so after a crash or a lost answer the payment can always be resolved from the database and the provider.
/// </summary>
public class BookingProcessor(Store store, PaymentClient payments, ILogger<BookingProcessor> logger)
{
    /// <summary>How long one request works on a booking before it answers with a 5xx.</summary>
    public static readonly TimeSpan TimeBudget = TimeSpan.FromSeconds(20);

    // The provider may forget a key after 24 hours, and would then charge again. Charges are not re-sent after
    // the first limit. After the second one no request can still be running, so a missing charge is conclusive.
    private static readonly TimeSpan StopSendingAfter = TimeSpan.FromHours(20);
    private static readonly TimeSpan GiveUpAfter = TimeSpan.FromHours(21);

    private static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(250);
    private const int MaxConnectionFailures = 3;

    /// <summary>Returns null when the event does not exist.</summary>
    public async Task<Booking?> BookAsync(string key, Guid eventId, string customerId)
    {
        using var budget = new CancellationTokenSource(TimeBudget);
        while (true)
        {
            var opened = await store.OpenBookingAsync(key, eventId, customerId);
            if (opened is null)
                return null;
            if (opened.Claim is { } claim)
                return await SettleAsync(claim, budget.Token);
            if (opened.Booking.Status != BookingStatus.Pending || budget.IsCancellationRequested)
                return opened.Booking;

            // Another request with this key is being processed, possibly by the other instance.
            await Task.Delay(RetryDelay);
        }
    }

    /// <summary>
    /// Settles the payment of a claimed booking. The result is still pending when the outcome of the payment
    /// could not be determined, and unreserved when the payment failed without taking money.
    /// </summary>
    public async Task<Booking> SettleAsync(Claim claim, CancellationToken ct)
    {
        try
        {
            if (await TrySettleAsync(claim, ct) is { } settled)
                return settled;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Out of time.
        }

        logger.LogWarning("Payment of booking {BookingId} is unresolved; it will be retried", claim.Booking.Id);
        await store.ReleaseLeaseAsync(claim);
        return claim.Booking;
    }

    private async Task<Booking?> TrySettleAsync(Claim claim, CancellationToken ct)
    {
        var booking = claim.Booking;
        var reference = booking.Id.ToString();
        var chargeKey = $"booking-{booking.Id}-{booking.Attempt}";
        var mustLookUp = !claim.NeverCharged;
        var failedAnswers = 0;
        var connectionFailures = 0;

        while (connectionFailures < MaxConnectionFailures)
        {
            ct.ThrowIfCancellationRequested();

            if (mustLookUp)
            {
                var charges = await payments.FindChargesAsync(reference, ct);
                if (charges is null)
                {
                    connectionFailures++;
                    await Task.Delay(RetryDelay, ct);
                    continue;
                }

                var succeeded = charges.Where(c => c.Status == "succeeded")
                    .OrderBy(c => c.ChargeId, StringComparer.Ordinal).ToList();
                if (succeeded.Count > 0)
                {
                    // More than one is not expected, but must never be left standing.
                    foreach (var extra in succeeded.Skip(1))
                    {
                        logger.LogError("Refunding extra charge {ChargeId} of booking {BookingId}",
                            extra.ChargeId, booking.Id);
                        if (!await payments.RefundAsync(extra.ChargeId, ct))
                            return null;
                    }

                    return await store.ConfirmAsync(claim, succeeded[0].ChargeId);
                }

                // Refunded outside this service: the customer has their money back, so there is no booking.
                if (charges.Count > 0)
                    return await store.FreeSeatAsync(claim, BookingStatus.Declined);

                // The provider repeats its error for this key and has no charge, so no money was taken.
                // A retry by the client needs a new key to have a chance of success.
                if (failedAnswers >= 2 || booking.AttemptAge > GiveUpAfter)
                {
                    logger.LogWarning("Payment attempt {Attempt} of booking {BookingId} failed without a charge",
                        booking.Attempt, booking.Id);
                    return await store.FreeSeatAsync(claim, BookingStatus.Unreserved);
                }

                if (booking.AttemptAge > StopSendingAfter)
                    return null;
            }

            mustLookUp = true;
            var result = await payments.ChargeAsync(
                booking.CustomerId, booking.AmountCents, reference, chargeKey, ct);

            switch (result.Outcome)
            {
                case ChargeOutcome.Succeeded:
                    return await store.ConfirmAsync(claim, result.ChargeId!);
                case ChargeOutcome.Declined:
                    return await store.FreeSeatAsync(claim, BookingStatus.Declined);
                case ChargeOutcome.Failed:
                    // One error may come from a gateway while the provider is still working. The second request
                    // tells these apart: it gets a 409 in that case, and the saved error otherwise.
                    failedAnswers++;
                    break;
                case ChargeOutcome.InProgress:
                    failedAnswers = 0;
                    break;
                default:
                    failedAnswers = 0;
                    connectionFailures++;
                    break;
            }

            await Task.Delay(RetryDelay, ct);
        }

        return null;
    }
}
