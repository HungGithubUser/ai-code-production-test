namespace BookingService;

/// <summary>
/// Finishes bookings whose request failed or whose instance stopped, and that the client has not
/// retried. Also refunds a charge that succeeded after its booking was declined.
/// Safe to run on both instances at once.
/// </summary>
public sealed class RecoveryWorker(
    BookingStore store,
    PaymentClient payments,
    BookingProcessor processor,
    ILogger<RecoveryWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await FinishStalledAsync(stoppingToken);
                await RefundAsync(stoppingToken);
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError(exception, "Recovery run failed");
            }
        }
    }

    private async Task FinishStalledAsync(CancellationToken stoppingToken)
    {
        foreach (var id in await store.FindStalledAsync())
        {
            stoppingToken.ThrowIfCancellationRequested();
            if (await store.TryClaimAsync(id) is { } claim)
            {
                await processor.SettleAsync(claim.Booking, claim.Lease);
            }
        }
    }

    private async Task RefundAsync(CancellationToken stoppingToken)
    {
        foreach (var booking in await store.ClaimRefundChecksAsync())
        {
            stoppingToken.ThrowIfCancellationRequested();
            try
            {
                foreach (var charge in await payments.FindSucceededAsync(booking.Id))
                {
                    await payments.RefundAsync(charge.ChargeId);
                    logger.LogWarning("Refunded charge {ChargeId} of declined booking {BookingId}",
                        charge.ChargeId, booking.Id);
                }
                await store.CompleteRefundCheckAsync(booking.Id);
            }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "Refund check failed for booking {BookingId}", booking.Id);
            }
        }
    }
}
