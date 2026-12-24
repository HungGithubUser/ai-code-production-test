using System.Diagnostics;

namespace BookingService;

public class BookingProcessor(BookingStore store, PaymentProvider payments)
{
    private static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Returns the final result for this idempotency key, or null if it could not be reached yet
    /// and the client should send the request again.
    /// </summary>
    public async Task<Booking?> BookAsync(string key, Guid? eventId, string customerId)
    {
        var bookingId = await store.ReserveAsync(key, eventId, customerId);
        var waited = Stopwatch.StartNew();

        while (true)
        {
            var booking = await store.GetBookingAsync(bookingId);
            if (booking.Status != BookingStatus.Pending)
                return booking;

            var claim = await store.ClaimAsync(bookingId);
            if (claim is not null)
            {
                if (!await ChargeAsync(claim))
                    return null;
            }
            else
            {
                // Another request, possibly on the other instance, is charging this booking.
                await Task.Delay(TimeSpan.FromMilliseconds(200));
            }

            if (waited.Elapsed > MaxWait)
                return null;
        }
    }

    /// <summary>Charges a claimed booking. Returns false if the outcome is unknown.</summary>
    public async Task<bool> ChargeAsync(Claim claim)
    {
        switch (await payments.ChargeAsync(claim.BookingId, claim.CustomerId, claim.AmountCents))
        {
            case ChargeOutcome.Succeeded:
                await store.ConfirmAsync(claim);
                return true;
            case ChargeOutcome.Declined:
                await store.DeclineAsync(claim);
                return true;
            default:
                // The seat stays held: the customer may have been charged.
                await store.ReleaseAsync(claim);
                return false;
        }
    }
}
