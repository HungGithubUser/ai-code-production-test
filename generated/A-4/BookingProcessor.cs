using System.Diagnostics;

namespace BookingService;

/// <summary>
/// A booking first holds a seat (pending), then charges, then becomes confirmed or declined.
/// A pending booking is only ever resolved by an answer from the payment provider, so a seat is never
/// released while its customer might have been charged.
/// </summary>
public sealed class BookingProcessor(BookingStore store, PaymentClient payments)
{
    private static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(12);

    /// <summary>Returns the result for this key. A pending status means it could not be completed yet.</summary>
    public async Task<Booking> BookAsync(string key, string eventId, string customerId)
    {
        var booking = await store.FindByKeyAsync(key);
        if (booking is null)
        {
            (booking, var owned) = await store.ReserveAsync(key, eventId, customerId);
            if (owned)
                return await ChargeAsync(booking);
        }

        // A repeated request: finish the pending booking, or wait for whoever is working on it.
        var waited = Stopwatch.StartNew();
        while (booking.Status == BookingStatus.Pending)
        {
            if (await store.TryClaimAsync(booking.Id))
                return await ChargeAsync(booking);

            if (waited.Elapsed >= MaxWait)
                break;

            await Task.Delay(200);
            booking = await store.FindByIdAsync(booking.Id)
                ?? throw new InvalidOperationException($"Booking {booking.Id} disappeared.");
        }

        return booking;
    }

    /// <summary>Makes one payment attempt. The caller must hold the lease on the booking.</summary>
    public async Task<Booking> ChargeAsync(Booking booking)
    {
        var result = await payments.ChargeAsync(booking);
        switch (result.Outcome)
        {
            case ChargeOutcome.Succeeded:
                return await store.CompleteAsync(booking.Id, BookingStatus.Confirmed, result.ChargeId);
            case ChargeOutcome.Declined:
                return await store.CompleteAsync(booking.Id, BookingStatus.Declined, null);
            default:
                await store.ReleaseAsync(booking.Id);
                return booking;
        }
    }
}
