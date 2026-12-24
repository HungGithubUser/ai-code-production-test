namespace BookingService;

/// <summary>
/// Finishes bookings left pending by a crash, a provider outage or a client that stopped retrying,
/// so that no charge stays without a booking and no seat stays held forever.
/// </summary>
public sealed class Reconciler(Store store, IServiceProvider services, ILogger<Reconciler> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                var ids = await store.FindAbandonedAsync(stoppingToken);
                var options = new ParallelOptions { MaxDegreeOfParallelism = 5, CancellationToken = stoppingToken };
                // Resolved per booking so the HTTP client factory can keep rotating its connections.
                await Parallel.ForEachAsync(ids, options, async (id, _) =>
                    await services.GetRequiredService<BookingProcessor>().TrySettleAsync(id));
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError(ex, "Reconciling pending bookings failed");
            }
        }
    }
}
