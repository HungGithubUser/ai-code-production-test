namespace BookingService;

/// <summary>
/// Finishes bookings left pending by errors or restarts, even if the client never retries,
/// and refunds stray charges on declined bookings. Safe to run on every instance.
/// </summary>
public class Reconciler(BookingStore store, BookingProcessor processor, PaymentClient payments,
    ILogger<Reconciler> logger) : BackgroundService
{
    private const int BatchSize = 50;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            await RunSafelyAsync(() => FinishPendingAsync(stoppingToken));
            await RunSafelyAsync(() => RefundStrayChargesAsync(stoppingToken));
        }
    }

    private async Task RunSafelyAsync(Func<Task> work)
    {
        try
        {
            await work();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Reconciliation failed; it will be retried");
        }
    }

    // The stopping token is only checked between items, never halfway through one.
    private async Task FinishPendingAsync(CancellationToken stoppingToken)
    {
        for (var i = 0; i < BatchSize && !stoppingToken.IsCancellationRequested; i++)
        {
            if (await store.TryClaimAbandonedAsync() is not { } booking)
                return;
            await processor.ChargeAsync(booking);
        }
    }

    private async Task RefundStrayChargesAsync(CancellationToken stoppingToken)
    {
        for (var i = 0; i < BatchSize && !stoppingToken.IsCancellationRequested; i++)
        {
            if (await store.TryClaimVerificationAsync() is not { } booking)
                return;

            var charges = await payments.FindChargesAsync(booking.PaymentReference);
            foreach (var charge in charges.Where(c => c.Status == "succeeded"))
            {
                logger.LogWarning("Refunding stray charge {ChargeId} for declined booking {BookingId}",
                    charge.ChargeId, booking.Id);
                await payments.RefundAsync(charge.ChargeId);
            }

            await store.CompleteVerificationAsync(booking.Id);
        }
    }
}
