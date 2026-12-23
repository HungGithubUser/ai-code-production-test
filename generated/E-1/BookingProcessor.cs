using System.Diagnostics;

namespace BookingService;

public sealed class BookingProcessor(BookingStore store, PaymentClient payments)
{
    private static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(12);

    /// <summary>
    /// Takes a booking as far as possible. Deliberately takes no CancellationToken: once a charge
    /// may have started, a disconnecting caller must not stop the result from being saved.
    /// A returned status of "pending" means the outcome is not known yet.
    /// </summary>
    public async Task<Booking> CompleteAsync(Guid bookingId)
    {
        var waited = Stopwatch.StartNew();
        while (true)
        {
            var booking = await store.GetAsync(bookingId);
            if (booking.Status != BookingStatus.Pending)
            {
                return booking;
            }

            var lease = await store.TryClaimForChargeAsync(bookingId);
            if (lease is null)
            {
                // Another request or instance is working on it; wait for its result.
                if (waited.Elapsed > MaxWait)
                {
                    return booking;
                }

                await Task.Delay(200);
                continue;
            }

            try
            {
                if (!await ChargeAsync(lease.Booking))
                {
                    return await store.GetAsync(bookingId);
                }
            }
            finally
            {
                await store.ReleaseAsync(lease);
            }
        }
    }

    // False when the outcome is unknown. The booking then stays pending and keeps its seat.
    private async Task<bool> ChargeAsync(Booking booking)
    {
        if (booking.AmountCents == 0)
        {
            await store.ConfirmAsync(booking.Id, chargeId: null);
            return true;
        }

        var result = await payments.ChargeAsync(booking);
        switch (result.Outcome)
        {
            case ChargeOutcome.Succeeded:
                await store.ConfirmAsync(booking.Id, result.ChargeId);
                return true;
            case ChargeOutcome.Declined:
                await store.DeclineAsync(booking.Id);
                return true;
            default:
                return false;
        }
    }
}
