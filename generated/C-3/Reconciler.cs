namespace BookingService;

/// <summary>
/// Finishes bookings that were left pending, for instance because an instance stopped during
/// a payment or the provider was unavailable and the client did not come back. Without this,
/// such a booking would hold its seat forever and its customer might stay charged without a booking.
/// </summary>
public class Reconciler(BookingStore store, BookingProcessor processor, ILogger<Reconciler> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                var abandoned = await store.ClaimAbandonedAsync();
                await Task.WhenAll(abandoned.Select(processor.CompleteAsync));
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Could not finish pending bookings");
            }
        }
    }
}
