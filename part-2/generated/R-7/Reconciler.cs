namespace BookingService;

/// <summary>
/// Settles bookings left pending by a crash or a provider failure when the client does not retry,
/// so no seat stays held and no charge stays without a booking.
/// </summary>
public class Reconciler(Store store, IServiceScopeFactory scopes, ILogger<Reconciler> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                while (!stoppingToken.IsCancellationRequested)
                {
                    var leaseToken = Guid.NewGuid();
                    if (await store.TryClaimStaleAsync(leaseToken) is not { } booking)
                        break;

                    using var scope = scopes.CreateScope();
                    await scope.ServiceProvider.GetRequiredService<BookingProcessor>()
                        .SettleAsync(booking, leaseToken);
                }
            }
            catch (Exception e)
            {
                logger.LogError(e, "Reconciliation failed; it will be tried again");
            }
        }
    }
}
