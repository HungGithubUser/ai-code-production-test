namespace BookingService;

/// <summary>
/// Finishes bookings left pending by a crash, a timeout or a provider error, even if the client
/// never retries. Without this, a customer could stay charged with no confirmed booking.
/// </summary>
public class PendingBookingWorker(
    BookingStore store, BookingProcessor processor, ILogger<PendingBookingWorker> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                // Bounded, so that a failing provider is not called in a tight loop.
                for (var i = 0; i < 20 && !stoppingToken.IsCancellationRequested; i++)
                {
                    var booking = await store.ClaimAbandonedAsync();
                    if (booking is null)
                    {
                        break;
                    }

                    await processor.SettleAsync(booking);
                }
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Could not process pending bookings");
            }
        }
    }
}
