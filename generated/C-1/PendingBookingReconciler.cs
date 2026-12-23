namespace BookingService;

/// <summary>
/// Finishes bookings left pending because the client stopped retrying or an instance died, so that
/// no customer stays charged without a booking and no seat stays held indefinitely.
/// </summary>
public sealed class PendingBookingReconciler(
    IServiceScopeFactory scopes,
    BookingStore store,
    ILogger<PendingBookingReconciler> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);

    // Leaves the client's own retries time to finish the booking first.
    private static readonly TimeSpan IdleBeforeTakeover = TimeSpan.FromSeconds(30);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                foreach (var id in await store.FindAbandonedAsync(IdleBeforeTakeover))
                {
                    if (stoppingToken.IsCancellationRequested)
                    {
                        break;
                    }

                    await using var scope = scopes.CreateAsyncScope();
                    var processor = scope.ServiceProvider.GetRequiredService<BookingProcessor>();
                    await processor.TryAttemptAsync(await store.GetBookingAsync(id));
                }
            }
            catch (Exception e)
            {
                logger.LogError(e, "Reconciling pending bookings failed");
            }
        }
    }
}
