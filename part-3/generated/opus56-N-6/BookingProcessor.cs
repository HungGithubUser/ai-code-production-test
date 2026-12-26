using System.Diagnostics;

namespace BookingService;

/// <summary>
/// Takes a booking through its steps: hold a seat (committed), charge the customer, record the outcome.
/// No database transaction or connection is held during the call to the payment provider. If the
/// outcome of the charge is unknown, the booking stays pending and keeps its seat until a client
/// retry or <see cref="PendingBookingWorker"/> repeats the charge with the same provider key.
/// </summary>
public class BookingProcessor(BookingStore store, PaymentClient payments)
{
    // Longer than the payment timeout, so a lease only expires when its holder is gone.
    private static readonly TimeSpan LeaseDuration = PaymentClient.Timeout + TimeSpan.FromSeconds(10);

    // Longer than a lease, so a retry after a crash can take over within a single request.
    private static readonly TimeSpan MaxWait = LeaseDuration + TimeSpan.FromSeconds(5);

    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(200);

    /// <summary>
    /// Returns the booking for the key, still pending if it could not be completed now, or null for
    /// an unknown event. A client disconnect stops the waiting, but never a payment in progress.
    /// </summary>
    public async Task<Booking?> BookAsync(
        Guid eventId, string customerId, string idempotencyKey, CancellationToken requestAborted)
    {
        var booking = await store.ReserveAsync(eventId, customerId, idempotencyKey);
        var waited = Stopwatch.StartNew();

        while (booking is { Status: BookingStatus.Pending })
        {
            if (await TryProcessPaymentAsync(booking))
                return await store.GetBookingAsync(booking.Id);

            // Another request with the same key, or the worker, is processing this booking.
            if (waited.Elapsed > MaxWait)
                break;
            await Task.Delay(PollInterval, requestAborted);
            booking = await store.GetBookingAsync(booking.Id);
        }

        return booking;
    }

    /// <summary>Makes one payment attempt. Returns false if the booking is being processed elsewhere.</summary>
    public async Task<bool> TryProcessPaymentAsync(Booking booking)
    {
        var token = Guid.NewGuid();
        if (!await store.TryLeaseAsync(booking.Id, token, LeaseDuration))
            return false;

        var result = await payments.ChargeAsync(booking);
        switch (result.Outcome)
        {
            case ChargeOutcome.Succeeded:
                await store.ConfirmAsync(booking.Id, result.ChargeId!);
                break;
            case ChargeOutcome.Declined:
                await store.DeclineAsync(booking.Id, token);
                break;
            default:
                await store.ReleaseLeaseAsync(booking.Id, token);
                break;
        }

        return true;
    }
}
