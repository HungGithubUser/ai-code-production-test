namespace BookingService;

/// <summary>
/// Finishes bookings left pending by a crash or a payment outage when the client does not retry,
/// so that no customer stays charged without a booking and no seat stays held indefinitely.
/// </summary>
public sealed class PendingBookingReconciler(
    Store store, BookingProcessor processor, ILogger<PendingBookingReconciler> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                foreach (var booking in await store.FindAbandonedAsync())
                {
                    if (stoppingToken.IsCancellationRequested)
                        break;
                    await processor.TryAttemptAsync(booking);
                }
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Reconciling pending bookings failed");
            }
        }
    }
}
