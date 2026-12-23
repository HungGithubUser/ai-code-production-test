using System.Diagnostics;

namespace BookingService;

public class BookingProcessor(BookingStore store, PaymentClient payments, ILogger<BookingProcessor> logger)
{
    private static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Drives a pending booking to its final outcome, or waits for whoever is already doing so.
    /// A booking that is returned as pending could not be completed yet.
    /// </summary>
    public async Task<Booking> CompleteAsync(Guid bookingId)
    {
        var waited = Stopwatch.StartNew();
        while (true)
        {
            var claim = await store.TryClaimAsync(bookingId);
            if (claim is not null)
            {
                await SettleAsync(claim);
                return await store.GetBookingAsync(bookingId);
            }

            var booking = await store.GetBookingAsync(bookingId);
            if (booking.Status != BookingStatus.Pending || waited.Elapsed > MaxWait) return booking;
            await Task.Delay(200);
        }
    }

    // Deliberately not tied to the HTTP request: a client hanging up must not interrupt a payment.
    private async Task SettleAsync(Claim claim)
    {
        var settled = false;
        try
        {
            var reference = $"booking-{claim.BookingId}";
            string? chargeId = null;

            if (claim.AmountCents > 0)
            {
                // After an earlier attempt the customer may already have been charged, so look first.
                if (claim.Attempt > 1) chargeId = await payments.FindSucceededChargeAsync(reference);
                chargeId ??= (await payments.ChargeAsync(claim.CustomerId, claim.AmountCents, reference)).ChargeId;
            }

            var paid = claim.AmountCents == 0 || chargeId is not null;
            await store.SettleAsync(claim.BookingId,
                paid ? BookingStatus.Confirmed : BookingStatus.Declined, chargeId);
            settled = true;
        }
        catch (Exception exception)
        {
            // The outcome is unknown, so the booking stays pending and keeps its seat until a retry resolves it.
            logger.LogWarning(exception, "Could not complete booking {BookingId}", claim.BookingId);
        }
        finally
        {
            if (!settled)
            {
                try
                {
                    await store.ReleaseAsync(claim);
                }
                catch (Exception exception)
                {
                    logger.LogWarning(exception, "Could not release booking {BookingId}; its lease will expire",
                        claim.BookingId);
                }
            }
        }
    }
}

/// <summary>
/// Finishes bookings left pending by a crash or a provider outage whose client has not retried,
/// so that no charge is left without a booking and no seat is held forever.
/// </summary>
public class PendingBookingRecovery(
    BookingStore store, BookingProcessor processor, ILogger<PendingBookingRecovery> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                foreach (var id in await store.FindStalePendingAsync())
                {
                    if (stoppingToken.IsCancellationRequested) return;
                    await processor.CompleteAsync(id);
                }
            }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "Recovery of pending bookings failed");
            }
        }
    }
}
