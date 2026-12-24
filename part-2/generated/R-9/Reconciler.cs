namespace BookingService;

/// <summary>
/// Finishes bookings left pending by a crash, a timeout or a provider failure, even if the client
/// never retries, so that no seat stays held and no charge stays without a booking.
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
                var leaseToken = Guid.NewGuid();
                while (!stoppingToken.IsCancellationRequested
                       && await store.ClaimDueAsync(leaseToken) is { } booking)
                {
                    await using var scope = scopes.CreateAsyncScope();
                    await scope.ServiceProvider.GetRequiredService<BookingProcessor>()
                        .SettleAsync(booking, leaseToken);
                }
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Reconciliation failed");
            }
        }
    }
}
