namespace BookingService;

/// <summary>
/// Finishes bookings left pending (client stopped retrying, provider was down, instance crashed),
/// so that a charged customer always ends up with a booking and no seat stays held forever.
/// </summary>
public sealed class PendingBookingReconciler(
    Database database,
    IServiceScopeFactory scopes,
    ILogger<PendingBookingReconciler> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                foreach (var id in await database.GetStalePendingAsync())
                {
                    if (stoppingToken.IsCancellationRequested)
                        break;

                    using var scope = scopes.CreateScope();
                    await scope.ServiceProvider.GetRequiredService<BookingProcessor>().TryProcessAsync(id);
                }
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Reconciling pending bookings failed");
            }
        }
    }
}
