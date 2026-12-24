namespace BookingService;

/// <summary>
/// Finishes bookings whose payment outcome was never recorded (crash, timeout, provider outage)
/// and whose client has not come back. The charge is repeated with the same provider idempotency
/// key: the customer ends up either charged once with a confirmed booking, or declined.
/// </summary>
public sealed class PendingBookingWorker(IServiceScopeFactory scopes, ILogger<PendingBookingWorker> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));

        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var store = scope.ServiceProvider.GetRequiredService<Store>();
                var processor = scope.ServiceProvider.GetRequiredService<BookingProcessor>();

                foreach (var key in await store.FindAbandonedKeysAsync())
                {
                    stoppingToken.ThrowIfCancellationRequested();

                    // The other instance or a client retry may have claimed it in the meantime.
                    if (await store.TryClaimAsync(key) is { } booking)
                    {
                        await processor.ChargeAsync(booking);
                    }
                }
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError(exception, "Could not process pending bookings");
            }
        }
    }
}
