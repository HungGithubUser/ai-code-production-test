using System.Diagnostics;

namespace BookingService;

public class BookingProcessor(BookingStore store, PaymentClient payments)
{
    private static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Returns the result for an idempotency key. A booking that is still pending
    /// in the returned value could not be completed in this request.
    /// </summary>
    /// <param name="aborted">
    /// Only stops waiting for someone else's work. A reservation or charge that has started
    /// always runs to the end, also when the client has gone away.
    /// </param>
    public async Task<Booking> BookAsync(string key, string eventId, string customerId, CancellationToken aborted)
    {
        var booking = await store.FindByKeyAsync(key);
        if (booking is null)
        {
            (booking, var owned) = await store.ReserveAsync(key, eventId, customerId);
            if (owned)
                return await CompleteAsync(booking);
        }

        // A repeated request. If the first one is still busy, wait for its result;
        // if it stopped without one, take over.
        var waited = Stopwatch.StartNew();
        while (booking.Status == BookingStatus.Pending)
        {
            if (await store.TryClaimAsync(booking.Id))
                return await CompleteAsync(booking);

            if (waited.Elapsed > MaxWait)
                break;

            await Task.Delay(100, aborted);
            booking = (await store.FindByKeyAsync(key))!;
        }

        return booking;
    }

    /// <summary>Charges a pending booking and records the outcome. The caller must hold the lease.</summary>
    public async Task<Booking> CompleteAsync(Booking booking)
    {
        var outcome = await payments.ChargeAsync(booking);
        switch (outcome.Result)
        {
            case ChargeResult.Succeeded:
                await store.FinishAsync(booking.Id, BookingStatus.Confirmed, outcome.ChargeId);
                break;
            case ChargeResult.Declined:
                await store.FinishAsync(booking.Id, BookingStatus.Declined, null);
                break;
            default:
                await store.ReleaseAsync(booking.Id);
                break;
        }

        return (await store.FindByKeyAsync(booking.Key))!;
    }
}
