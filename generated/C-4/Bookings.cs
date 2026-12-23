using System.Diagnostics;

namespace BookingService;

public class Bookings(Store store, PaymentClient payments)
{
    // Must be well above PaymentClient.Timeout, so a lease never expires during a live payment call.
    private static readonly TimeSpan Lease = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(12);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// Returns the booking recorded for this idempotency key, creating and paying for it if needed.
    /// A pending result means the outcome is still unknown. Null means the event does not exist.
    /// </summary>
    /// <param name="clientGone">Only stops waiting. Work that has started is always finished.</param>
    public async Task<Booking?> BookAsync(Guid? eventId, string key, string customerId, CancellationToken clientGone)
    {
        var booking = await store.FindByKeyAsync(key);
        if (booking is null && eventId is not null)
            booking = await store.ReserveAsync(eventId.Value, key, customerId);
        if (booking is null)
            return null;

        var waiting = Stopwatch.StartNew();
        while (booking.Status == BookingStatus.Pending)
        {
            var (claimed, result) = await TrySettleAsync(booking);
            if (claimed)
                return result;

            // Another request, possibly on the other instance, is paying for this booking.
            if (waiting.Elapsed > MaxWait)
                break;
            await Task.Delay(PollInterval, clientGone);
            booking = await store.FindByIdAsync(booking.Id) ?? booking;
        }

        return booking;
    }

    /// <summary>
    /// Charges for a pending booking and records the answer, unless someone else is already doing so.
    /// </summary>
    public async Task<(bool Claimed, Booking Booking)> TrySettleAsync(Booking booking)
    {
        var token = await store.TryClaimAsync(booking.Id, Lease);
        if (token is null)
            return (false, booking);

        var payment = await payments.ChargeAsync(booking);
        switch (payment.Outcome)
        {
            case PaymentOutcome.Succeeded:
                await store.CompleteAsync(booking.Id, BookingStatus.Confirmed, payment.ChargeId);
                break;
            case PaymentOutcome.Declined:
                await store.CompleteAsync(booking.Id, BookingStatus.Declined, null);
                break;
            default:
                // Keep the seat held and let the next retry ask the provider again.
                await store.ReleaseLeaseAsync(booking.Id, token.Value);
                break;
        }

        return (true, await store.FindByIdAsync(booking.Id) ?? booking);
    }
}
