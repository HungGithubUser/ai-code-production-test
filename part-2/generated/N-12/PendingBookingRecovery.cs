namespace BookingService;

/// <summary>
/// Finishes bookings left pending by a crash, a database error or an unanswered payment call,
/// even if the client never retries. Safe to run on every instance.
/// </summary>
public sealed class PendingBookingRecovery(
    BookingStore store, BookingProcessor processor, ILogger<PendingBookingRecovery> logger) : BackgroundService
{
    private const int BatchSize = 50;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                for (var i = 0; i < BatchSize && !stoppingToken.IsCancellationRequested; i++)
                {
                    var booking = await store.TryClaimAbandonedAsync();
                    if (booking is null)
                    {
                        break;
                    }

                    await processor.SettleAsync(booking);
                }
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Recovery of pending bookings failed");
            }
        }
    }
}
