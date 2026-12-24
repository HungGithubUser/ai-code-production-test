using System.Diagnostics;

namespace BookingService;

public sealed class BookingProcessor(Store store, PaymentClient payments, ILogger<BookingProcessor> logger)
{
    private static readonly TimeSpan MaxWaitForOtherWorker = TimeSpan.FromSeconds(12);

    /// <summary>
    /// Takes a pending booking to its final state. Returns it still pending if the payment outcome
    /// could not be established. Deliberately ignores client disconnects.
    /// </summary>
    public async Task<Booking> SettleAsync(Booking booking)
    {
        var waiting = Stopwatch.StartNew();
        while (booking.Status == BookingStatus.Pending)
        {
            if (await TryAttemptAsync(booking))
                return await store.GetAsync(booking.Id);

            // A concurrent request with the same key, or the reconciler, is charging right now.
            if (waiting.Elapsed > MaxWaitForOtherWorker)
                break;
            await Task.Delay(200);
            booking = await store.GetAsync(booking.Id);
        }
        return booking;
    }

    /// <summary>Makes one payment attempt. Returns false if the booking could not be leased.</summary>
    public async Task<bool> TryAttemptAsync(Booking booking)
    {
        var token = Guid.NewGuid();
        if (!await store.TryLeaseAsync(booking.Id, token))
            return false;

        try
        {
            var result = await payments.ChargeAsync(booking);
            if (result.Outcome == ChargeOutcome.Declined)
            {
                await store.DeclineAsync(booking.Id, token);
            }
            else if (result.Outcome == ChargeOutcome.Succeeded
                     && !await store.ConfirmAsync(booking.Id, result.ChargeId!)
                     && (await store.GetAsync(booking.Id)).Status == BookingStatus.Declined)
            {
                // Only possible if this worker stalled past its lease and another one gave up the seat.
                logger.LogError("Refunding charge {ChargeId}: booking {BookingId} was already declined",
                    result.ChargeId, booking.Id);
                await payments.RefundAsync(result.ChargeId!);
            }
        }
        finally
        {
            await store.ReleaseLeaseAsync(booking.Id, token);
        }
        return true;
    }
}
