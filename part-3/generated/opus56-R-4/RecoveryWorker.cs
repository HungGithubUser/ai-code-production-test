namespace BookingService;

/// <summary>
/// Finishes bookings that were left pending by a crash or a provider outage, also when the client
/// never retries. Runs in every instance; the lease keeps them from doing the same work.
/// </summary>
public sealed class RecoveryWorker(
    BookingStore store, BookingProcessor processor, ILogger<RecoveryWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    var ids = await store.GetUnfinishedAsync(50, stoppingToken);
                    await Parallel.ForEachAsync(ids,
                        new ParallelOptions { MaxDegreeOfParallelism = 10, CancellationToken = stoppingToken },
                        async (id, _) => await processor.TryProcessAsync(id));
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    logger.LogError(e, "Recovery of pending bookings failed; trying again.");
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal shutdown.
        }
    }
}
