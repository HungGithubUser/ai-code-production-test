namespace BookingService;

/// <summary>
/// Completes bookings whose payment outcome was never recorded (provider unreachable, instance
/// stopped) and that the client has not retried. Without this, a customer could stay charged
/// without a booking, and the seat would stay held.
/// </summary>
public sealed class PendingBookingRecovery(
    IServiceScopeFactory scopes,
    BookingStore store,
    ILogger<PendingBookingRecovery> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan IdleBeforeRecovery = TimeSpan.FromSeconds(60);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                foreach (var booking in await store.FindAbandonedAsync(IdleBeforeRecovery, limit: 20))
                {
                    if (stoppingToken.IsCancellationRequested)
                    {
                        return;
                    }

                    using var scope = scopes.CreateScope();
                    await scope.ServiceProvider.GetRequiredService<BookingProcessor>().ResumeAsync(booking);
                }
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Recovery of pending bookings failed");
            }
        }
    }
}
