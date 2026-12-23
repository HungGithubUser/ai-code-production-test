using System.Diagnostics;

namespace BookingService;

public sealed class BookingProcessor(BookingStore store, PaymentClient payments, ILogger<BookingProcessor> logger)
{
    private static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(25);

    public static string Reference(Guid bookingId) => $"booking-{bookingId}";

    /// <summary>
    /// Brings a booking to a final state if possible. If another request or instance is
    /// already doing that, waits for its result. The result may still be pending.
    /// </summary>
    public async Task<Booking> CompleteAsync(Guid bookingId)
    {
        var waited = Stopwatch.StartNew();
        while (true)
        {
            var booking = await store.GetBookingAsync(bookingId);
            if (booking.Status != BookingStatus.Pending)
            {
                return booking;
            }

            if (await TryPayAsync(bookingId) || waited.Elapsed > MaxWait)
            {
                return await store.GetBookingAsync(bookingId);
            }

            await Task.Delay(200);
        }
    }

    /// <summary>Makes one payment attempt. Returns false if the booking could not be claimed.</summary>
    public async Task<bool> TryPayAsync(Guid bookingId)
    {
        var token = Guid.NewGuid();
        var booking = await store.ClaimAsync(bookingId, token);
        if (booking is null)
        {
            return false;
        }

        try
        {
            if (booking.AmountCents == 0)
            {
                await store.ConfirmAsync(booking.Id, null);
                return true;
            }

            var reference = Reference(booking.Id);

            // An earlier attempt may have charged without the answer reaching us.
            var chargeId = booking.Attempts > 1
                ? (await payments.FindSucceededChargesAsync(reference)).FirstOrDefault()
                : null;
            chargeId ??= await payments.ChargeAsync(booking.CustomerId, booking.AmountCents, reference);

            if (chargeId is null)
            {
                await store.DeclineAsync(booking.Id, token);
            }
            else
            {
                await store.ConfirmAsync(booking.Id, chargeId);
            }
        }
        catch (Exception exception)
        {
            // The booking stays pending and keeps its seat until the outcome is known.
            logger.LogWarning(exception, "Booking {BookingId} could not be completed yet", booking.Id);
            await store.ReleaseAsync(booking.Id, token);
        }

        return true;
    }
}

/// <summary>
/// Finishes bookings whose client never came back, and refunds late charges on declined bookings.
/// Safe to run on every instance: each item is claimed in the database first.
/// </summary>
public sealed class RecoveryWorker(
    BookingStore store, BookingProcessor processor, PaymentClient payments, ILogger<RecoveryWorker> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                foreach (var id in await store.FindStalledAsync())
                {
                    if (stoppingToken.IsCancellationRequested) return;
                    await processor.TryPayAsync(id);
                }

                foreach (var id in await store.ClaimReconciliationsAsync())
                {
                    if (stoppingToken.IsCancellationRequested) return;
                    await ReconcileAsync(id);
                }
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Recovery run failed");
            }
        }
    }

    private async Task ReconcileAsync(Guid bookingId)
    {
        try
        {
            foreach (var chargeId in await payments.FindSucceededChargesAsync(BookingProcessor.Reference(bookingId)))
            {
                await payments.RefundAsync(chargeId);
                logger.LogWarning("Refunded charge {ChargeId} of declined booking {BookingId}", chargeId, bookingId);
            }

            await store.FinishReconciliationAsync(bookingId);
        }
        catch (Exception exception)
        {
            // reconcile_after was moved forward when claimed, so this is retried later.
            logger.LogWarning(exception, "Reconciling booking {BookingId} failed", bookingId);
        }
    }
}
