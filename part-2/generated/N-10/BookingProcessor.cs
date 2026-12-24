using System.Diagnostics;

namespace BookingService;

public sealed class BookingProcessor(BookingStore store, PaymentClient payments)
{
    private static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(150);

    /// <summary>
    /// Returns the final result for the key, or null when the booking could not be completed now
    /// and the client should send the same request again.
    /// </summary>
    public async Task<Booking?> BookAsync(string key, Guid? eventId, string customerId)
    {
        var waited = Stopwatch.StartNew();
        while (true)
        {
            var booking = await store.FindByKeyAsync(key);
            if (booking is null)
            {
                booking = await store.TryCreateAsync(key, eventId, customerId);
                if (booking is { Status: BookingStatus.Pending })
                    return await SettleAsync(booking); // We created it, so we hold the lease.
            }
            else if (booking.Status == BookingStatus.Pending)
            {
                if (await store.TryClaimAsync(booking.Id) is { } claimed)
                    return await SettleAsync(claimed);
                booking = null; // Another request is paying for it: wait for its result.
            }

            if (booking is not null && booking.Status != BookingStatus.Pending)
                return booking;

            if (waited.Elapsed > MaxWait)
                return null;

            await Task.Delay(PollInterval);
        }
    }

    /// <summary>
    /// Pays for a pending booking that the caller has leased. Returns null if the outcome is still unknown;
    /// the booking then keeps its seat until a retry or the reconciler learns the outcome.
    /// </summary>
    public async Task<Booking?> SettleAsync(Booking booking)
    {
        // The provider is not asked to charge nothing.
        var result = booking.AmountCents == 0
            ? new ChargeResult(ChargeOutcome.Succeeded)
            : await payments.ChargeAsync(booking);

        switch (result.Outcome)
        {
            case ChargeOutcome.Succeeded:
                return await store.FinishAsync(booking.Id, BookingStatus.Confirmed, result.ChargeId);
            case ChargeOutcome.Declined:
                return await store.FinishAsync(booking.Id, BookingStatus.Declined, null);
            default:
                await store.ReleaseAsync(booking);
                return null;
        }
    }
}
