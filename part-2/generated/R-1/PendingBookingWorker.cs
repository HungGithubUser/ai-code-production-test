namespace BookingService;

/// <summary>
/// Finishes bookings that were left pending (crash, provider outage, client that stopped retrying),
/// so that no seat stays held and no charge stays without a booking.
/// </summary>
public sealed class PendingBookingWorker(
    BookingStore store, IServiceScopeFactory scopes, ILogger<PendingBookingWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                var due = await store.FindDueAsync(limit: 20);
                var options = new ParallelOptions { MaxDegreeOfParallelism = 5, CancellationToken = stoppingToken };
                await Parallel.ForEachAsync(due, options, async (id, _) =>
                {
                    await using var scope = scopes.CreateAsyncScope();
                    await scope.ServiceProvider.GetRequiredService<BookingProcessor>().TrySettleAsync(id);
                });
            }
            catch (Exception e) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError(e, "Processing pending bookings failed");
            }
        }
    }
}
