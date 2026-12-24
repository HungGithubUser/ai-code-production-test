namespace BookingService;

/// <summary>
/// Finishes bookings that were left pending, for example because an instance stopped during a
/// payment or the client gave up retrying. Without this a customer could stay charged with no
/// booking, and the seat would stay held.
/// </summary>
public sealed class Reconciler(BookingStore store, BookingProcessor processor, ILogger<Reconciler> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                foreach (var id in await store.FindAbandonedAsync())
                {
                    if (stoppingToken.IsCancellationRequested)
                        break;

                    // The claim fails if the other instance or a client retry got there first.
                    var leaseToken = Guid.NewGuid();
                    var booking = await store.TryClaimAsync(id, leaseToken);
                    if (booking is not null)
                        await processor.ProcessAsync(booking, leaseToken, isNew: false);
                }
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Reconciling pending bookings failed");
            }
        }
    }
}
