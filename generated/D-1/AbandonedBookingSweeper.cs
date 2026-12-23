namespace BookingService;

/// <summary>
/// Cleans up after payments with an unknown outcome (provider timeout, crash, lost database
/// connection) that the client did not retry: frees the seat and refunds any charge.
/// </summary>
public sealed class AbandonedBookingSweeper(
    BookingStore store,
    PaymentClient payments,
    ILogger<AbandonedBookingSweeper> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(10);

    // How long a client has to retry. Must be well above PaymentClient.Timeout.
    private static readonly TimeSpan PendingTimeout = TimeSpan.FromSeconds(60);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await SweepAsync(stoppingToken);
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError(exception, "Sweeping abandoned bookings failed");
            }
        }
    }

    private async Task SweepAsync(CancellationToken cancellationToken)
    {
        await store.ExpireStaleAsync(PendingTimeout, cancellationToken);

        foreach (var check in await store.GetDueRefundChecksAsync(cancellationToken))
        {
            try
            {
                await payments.RefundAllAsync(check.BookingId, cancellationToken);
                await store.CompleteRefundCheckAsync(check, cancellationToken);
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning(exception, "Refund check for booking {BookingId} failed", check.BookingId);
                await store.PostponeRefundCheckAsync(check, cancellationToken);
            }
        }
    }
}
