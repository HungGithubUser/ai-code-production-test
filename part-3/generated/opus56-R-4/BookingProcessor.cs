using System.Net;

namespace BookingService;

/// <summary>
/// Takes a pending booking (seat already held) to confirmed or declined.
///
/// The booking id is the provider reference, and "booking id + attempt number" is the provider
/// idempotency key. Rules that keep it at one charge:
/// - After an unclear result, the same key is sent again; the provider then repeats its answer.
/// - Before any repeated send, the charges are looked up by reference, because the provider may
///   have removed a key that is older than 24 hours.
/// - A new key is used only when the provider has answered the current one with an error (which it
///   would repeat forever) and the lookup shows that no money was taken.
/// The lease only avoids duplicate work. Safety does not depend on it, so it may expire.
/// </summary>
public sealed class BookingProcessor(BookingStore store, PaymentClient payments, ILogger<BookingProcessor> logger)
{
    // The lease outlives the time budget, so normally a worker stops before its lease expires.
    private static readonly TimeSpan PaymentBudget = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan LeaseDuration = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(25);
    private const int MaxFailuresPerRun = 3;

    // An error other than 500 can come from a gateway while the provider is still processing.
    // The key must have this age before such an error counts as the provider's final answer.
    private static readonly TimeSpan AmbiguousErrorKeyAge = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Completes the booking, or waits for whoever is already doing that. The returned booking is
    /// still pending when the outcome could not be determined in time.
    /// </summary>
    public async Task<Booking> CompleteAsync(Guid bookingId)
    {
        var giveUpAt = Environment.TickCount64 + (long)MaxWait.TotalMilliseconds;
        while (true)
        {
            var booking = await store.GetBookingAsync(bookingId);
            if (booking.Status != BookingStatus.Pending)
                return booking;

            if (await TryProcessAsync(bookingId))
                return await store.GetBookingAsync(bookingId);

            if (Environment.TickCount64 >= giveUpAt)
                return booking;

            await Task.Delay(200);
        }
    }

    /// <summary>Returns false when the booking is not pending or is being processed elsewhere.</summary>
    public async Task<bool> TryProcessAsync(Guid bookingId)
    {
        var token = Guid.NewGuid();
        var booking = await store.AcquireLeaseAsync(bookingId, token, LeaseDuration);
        if (booking is null)
            return false;

        using var budget = new CancellationTokenSource(PaymentBudget);
        var settled = false;
        try
        {
            settled = await SettleAsync(booking, token, budget.Token);
        }
        catch (Exception e) when (e is PaymentUnavailableException or OperationCanceledException)
        {
            logger.LogWarning(e, "Payment of booking {BookingId} is unresolved.", bookingId);
        }

        if (!settled)
            await store.ReleaseLeaseAsync(bookingId, token);
        return true;
    }

    private async Task<bool> SettleAsync(Booking booking, Guid token, CancellationToken ct)
    {
        var reference = booking.Id.ToString();
        var attempt = booking.Attempt;
        var mayBeCharged = booking.ChargeSent;
        var failures = 0;

        while (true)
        {
            if (mayBeCharged)
            {
                var charges = await payments.FindChargesAsync(reference, ct);
                if (charges.Count > 0)
                    return await ConfirmAsync(booking.Id, token, charges, ct);
            }
            else
            {
                if (!await store.MarkChargeSentAsync(booking.Id, token))
                    return false;
                mayBeCharged = true;
            }

            ct.ThrowIfCancellationRequested();
            var result = await payments.ChargeAsync(
                booking.CustomerId, booking.AmountCents, reference, $"{reference}-{attempt}", ct);

            switch (result.Outcome)
            {
                case ChargeOutcome.Succeeded:
                {
                    // Only a booking that used several keys can have more than one charge.
                    var charges = attempt > 1 ? await payments.FindChargesAsync(reference, ct) : [];
                    return await ConfirmAsync(
                        booking.Id, token, charges.Count > 0 ? charges : [result.ChargeId!], ct);
                }

                case ChargeOutcome.Declined:
                {
                    var charges = attempt > 1 ? await payments.FindChargesAsync(reference, ct) : [];
                    return charges.Count > 0
                        ? await ConfirmAsync(booking.Id, token, charges, ct)
                        : await store.DeclineAsync(booking.Id, token);
                }

                case ChargeOutcome.InProgress:
                    // Poll until the provider is done or the time budget is used up.
                    await Task.Delay(300, ct);
                    continue;

                case ChargeOutcome.Failed:
                {
                    logger.LogWarning("Provider answered {StatusCode} for booking {BookingId}, attempt {Attempt}.",
                        (int)result.StatusCode!.Value, booking.Id, attempt);

                    // The provider can have taken the money and still have answered with an error.
                    var charges = await payments.FindChargesAsync(reference, ct);
                    if (charges.Count > 0)
                        return await ConfirmAsync(booking.Id, token, charges, ct);

                    var minimumAge = result.StatusCode == HttpStatusCode.InternalServerError
                        ? TimeSpan.Zero
                        : AmbiguousErrorKeyAge;
                    attempt = await store.StartNextAttemptAsync(booking.Id, token, minimumAge) ?? attempt;
                    break;
                }
            }

            if (++failures >= MaxFailuresPerRun)
                return false;
            await Task.Delay(300 * failures, ct);
        }
    }

    /// <summary>Keeps the first charge, refunds any other, and then confirms the booking.</summary>
    private async Task<bool> ConfirmAsync(Guid bookingId, Guid token, List<string> chargeIds, CancellationToken ct)
    {
        // Refund first: if it fails, the booking stays pending and the whole step is done again.
        foreach (var extra in chargeIds.Skip(1))
        {
            logger.LogWarning("Refunding extra charge {ChargeId} of booking {BookingId}.", extra, bookingId);
            await payments.RefundAsync(extra, ct);
        }

        return await store.ConfirmAsync(bookingId, token, chargeIds[0]);
    }
}
