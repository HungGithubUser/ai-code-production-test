using System.Diagnostics;

namespace BookingService;

public class BookingProcessor(BookingStore store, PaymentClient payments)
{
    /// <summary>How long a request waits for another request that is already charging the same booking.</summary>
    private static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(12);

    /// <summary>
    /// Returns the booking for this key (still pending if it could not be completed),
    /// or null if the event does not exist.
    /// Deliberately not cancellable: a client that disconnects must not interrupt a payment halfway.
    /// </summary>
    public async Task<Booking?> BookAsync(Guid? eventId, string idempotencyKey, string customerId)
    {
        var booking = await store.FindByKeyAsync(idempotencyKey);
        if (booking is null && eventId is not null)
            booking = await store.ReserveAsync(eventId.Value, idempotencyKey, customerId);

        return booking is null ? null : await CompleteAsync(booking);
    }

    public async Task<Booking> CompleteAsync(Booking booking)
    {
        var waited = Stopwatch.StartNew();
        while (booking.Status == BookingStatus.Pending)
        {
            var leaseToken = Guid.NewGuid();
            if (await store.TryClaimAsync(booking.Id, leaseToken))
                return await ChargeAsync(booking, leaseToken);

            if (waited.Elapsed > MaxWait)
                break;

            await Task.Delay(200);
            booking = (await store.FindByIdAsync(booking.Id))!;
        }

        return booking;
    }

    private async Task<Booking> ChargeAsync(Booking booking, Guid leaseToken)
    {
        // Free events have nothing to pay.
        var result = booking.AmountCents == 0 ? ChargeResult.Succeeded : await payments.ChargeAsync(booking);

        if (result == ChargeResult.Unknown)
        {
            // The seat stays held. A retry, or the recovery job, repeats the charge with the same key.
            await store.ReleaseAsync(booking.Id, leaseToken);
        }
        else
        {
            await store.CompleteAsync(booking.Id,
                result == ChargeResult.Succeeded ? BookingStatus.Confirmed : BookingStatus.Declined);
        }

        return (await store.FindByIdAsync(booking.Id))!;
    }
}
