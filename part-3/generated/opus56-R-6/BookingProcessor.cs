using System.Diagnostics;

namespace BookingService;

public record BookingResult(Booking? Booking, bool EventNotFound = false);

/// <summary>
/// Books in three steps: commit a pending booking that holds a seat, charge the customer, commit the
/// outcome. No database transaction is open during the payment. A booking whose payment outcome is
/// unknown stays pending, and keeps its seat, until a retry or the recovery worker finds out.
/// </summary>
public sealed class BookingProcessor(Store store, PaymentClient payments, ILogger<BookingProcessor> logger)
{
    private static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(200);

    public async Task<BookingResult> BookAsync(Guid eventId, string idempotencyKey, string customerId)
    {
        var started = Stopwatch.GetTimestamp();
        while (true)
        {
            var reservation = await store.ReserveAsync(eventId, idempotencyKey, customerId);
            if (reservation is { Booking: null })
                return new BookingResult(null, EventNotFound: true);

            if (reservation?.Claim is { } claim)
            {
                await RunPaymentAsync(claim);
                return new BookingResult(await store.FindBookingAsync(idempotencyKey));
            }

            if (reservation?.Booking is { } booking && booking.Status != BookingStatus.Pending)
                return new BookingResult(booking);

            // Another request with this key is being processed: wait for its result.
            if (Stopwatch.GetElapsedTime(started) > MaxWait)
                return new BookingResult(reservation?.Booking);
            await Task.Delay(PollInterval);
        }
    }

    /// <summary>Tries to settle the payment of a claimed booking and stores the outcome.</summary>
    public async Task RunPaymentAsync(Claim claim)
    {
        var booking = claim.Booking;

        // Unless this is the very first attempt, an earlier one may have charged without us knowing.
        if (!claim.FirstSend || booking.Attempt > 1)
        {
            var known = await payments.FindChargesAsync(booking);
            if (known is null)
            {
                await store.EndLeaseAsync(claim);
                return;
            }

            if (await SettleFromChargesAsync(claim, known))
                return;

            if (claim.KeyExpired)
            {
                // Sending the old key again could charge twice, and after this long no request is in flight.
                await store.ReleaseSeatAsync(claim);
                return;
            }
        }

        var result = await payments.ChargeAsync(booking, claim.FirstSend);
        switch (result.Outcome)
        {
            case ChargeOutcome.Succeeded:
                await store.ConfirmAsync(claim, result.ChargeId!);
                return;
            case ChargeOutcome.Declined:
                await store.DeclineAsync(claim);
                return;
        }

        // An error or a missing answer does not mean that no money was taken.
        var charges = await payments.FindChargesAsync(booking);
        if (charges is not null && await SettleFromChargesAsync(claim, charges))
            return;

        if (charges is not null && result.Outcome == ChargeOutcome.Failed)
            await store.ReleaseSeatAsync(claim);
        else
            await store.EndLeaseAsync(claim);
    }

    private async Task<bool> SettleFromChargesAsync(Claim claim, List<Charge> charges)
    {
        if (charges.Find(c => c.Status == "succeeded") is { } paid)
        {
            await store.ConfirmAsync(claim, paid.ChargeId!);
            return true;
        }

        if (charges.Exists(c => c.Status == "refunded"))
        {
            // This service never refunds, so someone reversed the payment by hand. Do not charge again.
            logger.LogWarning("The charge of booking {BookingId} was refunded before it was confirmed",
                claim.Booking.Id);
            await store.DeclineAsync(claim);
            return true;
        }

        return false;
    }
}
