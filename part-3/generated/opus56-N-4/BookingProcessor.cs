using System.Diagnostics;

namespace BookingService;

/// <summary>
/// Books in three steps: hold a seat (committed), charge the customer, record the outcome (committed).
/// If anything fails after the first step, the booking stays pending and a retry by the client
/// or <see cref="PendingBookingWorker"/> repeats the last two steps, on either instance.
/// </summary>
public sealed class BookingProcessor(Store store, PaymentClient payments)
{
    // Longer than a lease, so a retry can take over from an instance that crashed.
    private static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(35);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(200);

    /// <summary>
    /// Returns the booking for this idempotency key, or null when the event does not exist.
    /// The booking is still pending if it could not be completed now.
    /// </summary>
    public async Task<Booking?> BookAsync(Guid eventId, string idempotencyKey, string customerId)
    {
        var leaseToken = Guid.NewGuid();
        var waited = Stopwatch.StartNew();

        var booking = await store.FindByKeyAsync(idempotencyKey)
            ?? await store.ReserveAsync(eventId, idempotencyKey, customerId, leaseToken);

        while (booking is { Status: BookingStatus.Pending })
        {
            if (booking.LeaseToken == leaseToken)
            {
                return await CompletePaymentAsync(booking);
            }

            // Another request with this key came first: take over if it gave up, otherwise wait for its result.
            var leased = await store.TryLeaseAsync(booking.Id, leaseToken);
            if (leased is not null)
            {
                booking = leased;
                continue;
            }
            if (waited.Elapsed > MaxWait)
            {
                break;
            }
            await Task.Delay(PollInterval);
            booking = await store.GetBookingAsync(booking.Id);
        }

        return booking;
    }

    /// <summary>Makes one payment attempt for a booking whose lease the caller holds.</summary>
    public async Task<Booking?> CompletePaymentAsync(Booking booking)
    {
        var payment = await payments.ChargeAsync(booking);
        switch (payment.Outcome)
        {
            case PaymentOutcome.Succeeded:
                await store.ConfirmAsync(booking, payment.ChargeId!);
                break;
            case PaymentOutcome.Declined:
                await store.DeclineAsync(booking);
                break;
            default:
                await store.ReleaseLeaseAsync(booking);
                break;
        }

        return await store.GetBookingAsync(booking.Id);
    }
}
