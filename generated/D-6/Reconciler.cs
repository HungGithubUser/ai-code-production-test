namespace BookingService;

/// <summary>
/// Settles bookings that a request left open (timeout, provider error, crash):
/// a pending booking that was charged is confirmed, one without a charge releases its seat,
/// and a charge that turns up for a booking without a seat is refunded.
/// </summary>
public sealed class Reconciler(
    BookingStore store, PaymentClient payments, BookingOptions options, ILogger<Reconciler> logger)
    : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan WatchFor = TimeSpan.FromHours(24);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                var due = await store.GetDueAsync(limit: 100);
                await Parallel.ForEachAsync(
                    due,
                    new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = stoppingToken },
                    async (booking, ct) => await ReconcileSafelyAsync(booking, ct));
            }
            catch (Exception e) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError(e, "Reconciliation pass failed");
            }
        }
    }

    private async Task ReconcileSafelyAsync(Booking booking, CancellationToken ct)
    {
        try
        {
            await ReconcileAsync(booking, ct);
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(e, "Could not reconcile booking {BookingId}, will retry", booking.Id);
            await store.PostponeAsync(booking.Id, RetryDelay);
        }
    }

    private async Task ReconcileAsync(Booking booking, CancellationToken ct)
    {
        var charges = (await payments.FindChargesAsync(booking.Id, ct))
            .Where(c => c.Status == "succeeded")
            .ToList();

        if (booking.Status == BookingStatus.Pending)
        {
            if (charges.Count > 0)
                await store.ConfirmAsync(booking.Id, charges[0].ChargeId);
            else
                await store.AbandonAsync(booking, options.PendingTimeout);
            return;
        }

        foreach (var charge in charges)
        {
            logger.LogWarning("Refunding charge {ChargeId}: booking {BookingId} holds no seat",
                charge.ChargeId, booking.Id);
            await payments.RefundAsync(charge.ChargeId, ct);
        }

        await store.RescheduleWatchAsync(booking.Id, options.PendingTimeout, WatchFor);
    }
}
