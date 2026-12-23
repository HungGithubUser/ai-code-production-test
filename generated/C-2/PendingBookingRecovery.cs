namespace BookingService;

/// <summary>
/// Finishes bookings left pending by a crash, a provider failure or a client that stopped
/// retrying, so that no seat stays held and no charge stays without a booking. It repeats
/// the charge with the same key, which is the only way to get a definite answer.
/// </summary>
public class PendingBookingRecovery(
    BookingStore store,
    BookingProcessor processor,
    ILogger<PendingBookingRecovery> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                foreach (var booking in await store.FindAbandonedAsync())
                {
                    if (stoppingToken.IsCancellationRequested)
                    {
                        break;
                    }

                    await processor.TryPayAsync(booking);
                }
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Recovering pending bookings failed");
            }
        }
    }
}
