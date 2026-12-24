namespace BookingService;

/// <summary>
/// Finishes bookings left pending by a crash, a timeout or a client that stopped retrying,
/// so that no charge stays without a booking and no seat stays held.
/// </summary>
public sealed class PendingBookingWorker(
    IServiceScopeFactory scopes, BookingStore store, ILogger<PendingBookingWorker> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                var ids = await store.FindStalePendingAsync(20, stoppingToken);
                var options = new ParallelOptions
                {
                    MaxDegreeOfParallelism = 5,
                    CancellationToken = stoppingToken
                };
                await Parallel.ForEachAsync(ids, options, async (id, _) =>
                {
                    await using var scope = scopes.CreateAsyncScope();
                    await scope.ServiceProvider.GetRequiredService<BookingProcessor>().ResumeAsync(id);
                });
            }
            catch (Exception e) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError(e, "Could not process pending bookings");
            }
        }
    }
}
