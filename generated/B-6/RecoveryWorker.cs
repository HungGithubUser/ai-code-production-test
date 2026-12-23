namespace BookingService;

/// <summary>
/// Finishes work left behind by timeouts, crashes and restarts, also when the client never comes back.
/// Runs on every instance; the database lease keeps them from working on the same booking.
/// </summary>
public class RecoveryWorker(BookingStore store, BookingProcessor processor, ILogger<RecoveryWorker> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await RunAsync(await store.DuePendingAsync(), processor.RecoverAsync, stoppingToken);
                await RunAsync(await store.DueVerificationAsync(), processor.VerifyDeclinedAsync, stoppingToken);
            }
            catch (Exception e) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError(e, "Recovery run failed");
            }
        }
    }

    private Task RunAsync(List<Guid> ids, Func<Guid, Task> work, CancellationToken stoppingToken) =>
        Parallel.ForEachAsync(
            ids,
            new ParallelOptions { MaxDegreeOfParallelism = 5, CancellationToken = stoppingToken },
            async (id, _) =>
            {
                try
                {
                    await work(id);
                }
                catch (Exception e)
                {
                    logger.LogError(e, "Recovery of booking {BookingId} failed", id);
                }
            });
}
