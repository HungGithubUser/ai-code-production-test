using System.Diagnostics;

namespace BookingService;

public sealed class BookingProcessor(Store store, PaymentClient payments)
{
    // How long a duplicate request waits for the request that is doing the payment.
    private static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Brings a booking to an outcome. Returns it still pending when the outcome is not known yet.
    /// </summary>
    public async Task<Booking> CompleteAsync(Booking booking)
    {
        var waited = Stopwatch.StartNew();
        while (booking.Status == BookingStatus.Pending)
        {
            var token = Guid.NewGuid();
            if (await store.ClaimForChargeAsync(booking.Id, token))
            {
                switch (await payments.ChargeAsync(booking))
                {
                    case ChargeResult.Succeeded succeeded:
                        await store.ConfirmAsync(booking.Id, succeeded.ChargeId);
                        break;
                    case ChargeResult.Declined:
                        await store.DeclineAsync(booking.Id);
                        break;
                    default:
                        await store.ReleaseAsync(booking.Id, token);
                        break;
                }
                return await store.GetBookingAsync(booking.Id);
            }

            if (waited.Elapsed >= MaxWait)
            {
                break;
            }
            await Task.Delay(100);
            booking = await store.GetBookingAsync(booking.Id);
        }
        return booking;
    }
}
