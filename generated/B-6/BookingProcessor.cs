using System.Diagnostics;

namespace BookingService;

public class BookingProcessor(BookingStore store, PaymentClient payments)
{
    private static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(12);

    /// <summary>
    /// Brings a pending booking to its outcome, or waits for whoever is already doing that.
    /// The result can still be pending if the outcome is not known yet.
    /// </summary>
    public async Task<Booking> CompleteAsync(Booking booking)
    {
        var waited = Stopwatch.StartNew();
        while (booking.Status == BookingStatus.Pending)
        {
            var lease = await store.TryLeasePendingAsync(booking.Id);
            if (lease is not null)
            {
                await ChargeAsync(lease);
                return await store.GetAsync(booking.Id);
            }

            booking = await store.GetAsync(booking.Id);
            if (booking.Status != BookingStatus.Pending || waited.Elapsed >= MaxWait) break;
            await Task.Delay(200);
        }

        return booking;
    }

    public async Task RecoverAsync(Guid bookingId)
    {
        var lease = await store.TryLeasePendingAsync(bookingId);
        if (lease is not null) await ChargeAsync(lease);
    }

    public async Task VerifyDeclinedAsync(Guid bookingId)
    {
        var lease = await store.TryLeaseVerificationAsync(bookingId);
        if (lease is null) return;

        if (await payments.RefundAllAsync(lease.Booking))
            await store.FinishVerificationAsync(lease);
        else
            await store.RetryLaterAsync(lease);
    }

    // If anything here throws, the booking stays pending and is picked up again when the lease expires.
    private async Task ChargeAsync(Lease lease)
    {
        switch (await payments.ChargeAsync(lease.Booking))
        {
            case ChargeResult.Succeeded succeeded:
                await store.ConfirmAsync(lease.Booking.Id, succeeded.ChargeId);
                break;
            case ChargeResult.Declined:
                await store.DeclineAsync(lease.Booking.Id);
                break;
            default:
                await store.RetryLaterAsync(lease);
                break;
        }
    }
}
