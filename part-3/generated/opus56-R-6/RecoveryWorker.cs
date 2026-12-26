namespace BookingService;

/// <summary>
/// Settles bookings that were left pending by a crash or an unreachable payment provider, for clients
/// that do not retry. Safe to run on every instance: bookings are claimed in the database.
/// </summary>
public sealed class RecoveryWorker(Store store, BookingProcessor processor, ILogger<RecoveryWorker> logger)
    : BackgroundService
{
    private const int BatchSize = 10;
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    var claims = await store.ClaimAbandonedAsync(BatchSize);
                    await Task.WhenAll(claims.Select(processor.RunPaymentAsync));
                }
                catch (Exception e)
                {
                    logger.LogError(e, "Recovering pending bookings failed; trying again later");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // The service is stopping.
        }
    }
}
