namespace BookingService;

/// <summary>
/// Books in three steps: hold a seat (pending), charge, record the outcome. No database
/// transaction is open during the charge. While the outcome of the charge is unknown the
/// booking stays pending and keeps its seat, so a charge that did succeed always has a
/// seat; a client retry or the <see cref="RecoveryWorker"/> then repeats the charge with
/// the same provider idempotency key to learn the outcome.
/// </summary>
public sealed class BookingProcessor(Store store, PaymentClient payments, ILogger<BookingProcessor> logger)
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(200);

    // Long enough to take over from an instance that crashed while holding the lease.
    private static readonly TimeSpan MaxWait = Store.LeaseDuration + TimeSpan.FromSeconds(5);

    /// <summary>
    /// Returns the booking for the key, or null if the event does not exist. A booking that
    /// is still pending could not be completed yet.
    /// </summary>
    public async Task<Booking?> BookAsync(Guid eventId, string customerId, string idempotencyKey)
    {
        var leaseToken = Guid.NewGuid();

        var booking = await store.FindBookingByKeyAsync(idempotencyKey);
        if (booking is null)
        {
            if (await store.CreateBookingAsync(eventId, customerId, idempotencyKey, leaseToken) is not { } result)
            {
                return null;
            }

            booking = result.Booking;
            if (result.Created && booking.Status == BookingStatus.Pending)
            {
                return await SettleAsync(booking, leaseToken);
            }
        }

        // A repeated request: wait for whoever is working on the booking, or take over.
        var waitingSince = TimeProvider.System.GetTimestamp();
        while (booking.Status == BookingStatus.Pending)
        {
            if (await store.TryAcquireLeaseAsync(booking.Id, leaseToken))
            {
                return await SettleAsync(booking, leaseToken);
            }

            if (TimeProvider.System.GetElapsedTime(waitingSince) > MaxWait)
            {
                break;
            }

            await Task.Delay(PollInterval);
            booking = await store.GetBookingAsync(booking.Id);
        }

        return booking;
    }

    /// <summary>Charges for a pending booking and records the outcome. The caller must hold the lease.</summary>
    public async Task<Booking> SettleAsync(Booking booking, Guid leaseToken)
    {
        var charge = await payments.ChargeAsync(booking);
        if (charge.Outcome == ChargeOutcome.Unknown)
        {
            await store.ReleaseLeaseAsync(booking.Id, leaseToken);
            return booking;
        }

        var status = charge.Outcome == ChargeOutcome.Succeeded ? BookingStatus.Confirmed : BookingStatus.Declined;
        if (await store.CompleteBookingAsync(booking.Id, leaseToken, status, charge.ChargeId))
        {
            return booking with { Status = status };
        }

        // This process stalled past its lease and someone else took over; their result counts.
        var current = await store.GetBookingAsync(booking.Id);
        if (charge.ChargeId is { } chargeId && current.Status == BookingStatus.Declined)
        {
            try
            {
                await payments.RefundAsync(chargeId);
            }
            catch (Exception exception)
            {
                logger.LogCritical(exception,
                    "Charge {ChargeId} for declined booking {BookingId} must be refunded by hand", chargeId, booking.Id);
            }
        }

        return current;
    }
}
