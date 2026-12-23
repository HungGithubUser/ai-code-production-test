namespace BookingService;

/// <summary>
/// Finishes bookings left pending because a client stopped retrying or an instance died.
/// It repeats the charge with the same provider idempotency key, which either returns the
/// charge already made or makes it now, and then records the answer.
/// </summary>
public class Reconciler(Store store, Bookings bookings, ILogger<Reconciler> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan IdleBeforeTakingOver = TimeSpan.FromMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                foreach (var booking in await store.FindStaleAsync(IdleBeforeTakingOver, limit: 20))
                {
                    if (stoppingToken.IsCancellationRequested)
                        break;
                    await bookings.TrySettleAsync(booking);
                }
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Reconciliation failed; it will run again");
            }
        }
    }
}
