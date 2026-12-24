namespace BookingService;

/// <summary>
/// Finishes bookings left pending by a crash or a provider failure, so that a customer who was charged
/// gets the booking even if the client never asks again. Runs on every instance; leases prevent overlap.
/// </summary>
public sealed class RecoveryWorker(Store store, BookingProcessor processor, ILogger<RecoveryWorker> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                var due = await store.FindDueAsync(20, stoppingToken);
                var options = new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = stoppingToken };
                await Parallel.ForEachAsync(due, options, async (id, _) =>
                {
                    if (await store.TryClaimAsync(id) is { } token)
                        await processor.ProcessAsync(id, token);
                });
            }
            catch (Exception e) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError(e, "Recovery of pending bookings failed");
            }
        }
    }
}
