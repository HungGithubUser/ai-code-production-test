using System.Diagnostics;

namespace BookingService;

/// <summary>
/// The seat is taken before the customer is charged, so a successful charge always has a seat.
/// A pending booking keeps its seat until the provider says the charge succeeded or was declined.
/// Nothing here is cancelled when the client disconnects.
/// </summary>
public class BookingProcessor(BookingStore store, PaymentClient payments, ILogger<BookingProcessor> logger)
{
    private static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(15);

    /// <summary>Returns the booking for this key. It is still pending if it could not be completed.</summary>
    public async Task<Booking> BookAsync(string idempotencyKey, string eventId, string customerId)
    {
        var leaseToken = Guid.NewGuid();
        var (booking, created) = await store.CreateBookingAsync(idempotencyKey, eventId, customerId, leaseToken);

        if (created)
        {
            return booking.Status == BookingStatus.Pending
                ? await CompleteAsync(booking, leaseToken)
                : booking;
        }

        // A repeat of an earlier request. If that one is unfinished, take it over,
        // or wait while someone else is working on it.
        var waited = Stopwatch.StartNew();
        while (booking.Status == BookingStatus.Pending)
        {
            if (await store.TryClaimAsync(booking.Id, leaseToken))
                return await CompleteAsync(booking, leaseToken);

            if (waited.Elapsed > MaxWait)
                break;

            await Task.Delay(200);
            booking = await store.GetBookingAsync(booking.Id);
        }

        return booking;
    }

    /// <summary>Charges a pending booking. The caller must hold its lease.</summary>
    public async Task<Booking> CompleteAsync(Booking booking, Guid leaseToken)
    {
        var charge = await payments.ChargeAsync(booking);

        switch (charge.Outcome)
        {
            case ChargeOutcome.Succeeded:
                await store.ConfirmAsync(booking.Id, charge.ChargeId!);
                break;
            case ChargeOutcome.Declined:
                await store.DeclineAsync(booking.Id, leaseToken);
                break;
            default:
                await store.ReleaseLeaseAsync(booking.Id, leaseToken);
                break;
        }

        var current = await store.GetBookingAsync(booking.Id);

        // Only possible if this worker stalled past its lease and another one recorded a decline.
        if (charge.Outcome == ChargeOutcome.Succeeded && current.Status == BookingStatus.Declined)
        {
            logger.LogError("Refunding charge {ChargeId}: booking {BookingId} was already declined",
                charge.ChargeId, booking.Id);
            await payments.RefundAsync(charge.ChargeId!);
        }

        return current;
    }
}
