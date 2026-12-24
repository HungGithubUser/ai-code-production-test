namespace BookingService;

/// <summary>
/// Finishes bookings left pending by a crash, a provider outage or a client that stopped retrying,
/// so that no seat stays held and no charge stays without a booking.
/// </summary>
public class RecoveryWorker(BookingStore store, BookingProcessor processor, ILogger<RecoveryWorker> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                var ids = await store.GetStuckBookingsAsync(stoppingToken);
                var options = new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = stoppingToken };

                // Claims keep the two instances from working on the same booking.
                await Parallel.ForEachAsync(ids, options, async (id, _) => await processor.ProcessAsync(id));
            }
            catch (Exception e) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError(e, "Recovery of pending bookings failed");
            }
        }
    }
}
