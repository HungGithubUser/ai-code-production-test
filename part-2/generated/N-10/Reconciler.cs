namespace BookingService;

/// <summary>
/// Finishes bookings that were left pending (provider unreachable, instance stopped) and that the client
/// did not retry. It repeats the charge with the same idempotency key, which either returns the original
/// charge or makes the only one, so a charged customer always ends up with a confirmed booking.
/// </summary>
public sealed class Reconciler(BookingStore store, BookingProcessor processor, ILogger<Reconciler> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                // One lease at a time, so that no lease runs out while waiting its turn.
                while (!stoppingToken.IsCancellationRequested && await store.TryClaimAbandonedAsync() is { } booking)
                    await processor.SettleAsync(booking);
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Reconciling pending bookings failed");
            }
        }
    }
}
