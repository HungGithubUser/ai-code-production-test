namespace BookingService;

/// <summary>
/// Finishes bookings whose client never retried, so that nobody stays charged without a
/// booking and no seat stays reserved forever. Safe to run on every instance.
/// </summary>
public class Reconciler(Store store, IServiceScopeFactory scopes, ILogger<Reconciler> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                foreach (var id in await store.FindAbandonedAsync())
                {
                    if (stoppingToken.IsCancellationRequested)
                        return;

                    await using var scope = scopes.CreateAsyncScope();
                    await scope.ServiceProvider.GetRequiredService<BookingFlow>().ResumeAsync(id);
                }
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Reconciliation pass failed.");
            }
        }
    }
}
