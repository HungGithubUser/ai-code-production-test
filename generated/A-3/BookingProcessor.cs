using System.Diagnostics;

namespace BookingService;

public sealed class BookingProcessor(BookingStore store, PaymentClient payments, ILogger<BookingProcessor> logger)
{
    public static readonly TimeSpan PaymentTimeout = TimeSpan.FromSeconds(10);

    // Much longer than the payment timeout, so a lease only expires if its holder died or stalled.
    private static readonly TimeSpan Lease = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(12);
    private static readonly TimeSpan HeldSeatWait = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(200);

    /// <summary>
    /// Reserves a seat. If all remaining seats are held by payments in progress, waits briefly for them:
    /// "sold out" is only final once those seats are actually confirmed.
    /// </summary>
    public async Task<Reservation> ReserveAsync(Guid eventId, string key, string customerId)
    {
        var waited = Stopwatch.StartNew();
        while (true)
        {
            var reservation = await store.ReserveAsync(eventId, key, customerId);
            if (!reservation.SeatsHeld || waited.Elapsed > HeldSeatWait) return reservation;
            await Task.Delay(PollInterval);
        }
    }

    /// <summary>Drives a booking to a final state. It is still pending on return if that was not possible.</summary>
    public async Task<Booking> CompleteAsync(Booking booking)
    {
        var waited = Stopwatch.StartNew();
        while (booking.Status == BookingStatus.Pending)
        {
            var token = Guid.NewGuid();
            if (await store.TryClaimAsync(booking.Id, token, Lease))
            {
                await PayAsync(booking, token);
                return await store.GetAsync(booking.Id);
            }

            // Another request or instance is handling this booking.
            if (waited.Elapsed > MaxWait) break;
            await Task.Delay(PollInterval);
            booking = await store.GetAsync(booking.Id);
        }

        return booking;
    }

    private async Task PayAsync(Booking booking, Guid token)
    {
        string? chargeId;
        try
        {
            chargeId = await payments.ChargeAsync(booking);
        }
        catch (Exception exception)
        {
            // Outcome unknown: keep the seat held. A client retry or the reconciler asks again with the same key.
            logger.LogWarning(exception, "Payment for booking {BookingId} could not be completed", booking.Id);
            await store.ReleaseAsync(booking.Id, token);
            return;
        }

        if (chargeId is null)
            await store.DeclineAsync(booking.Id, token);
        else
            await store.ConfirmAsync(booking.Id, chargeId);
    }
}
