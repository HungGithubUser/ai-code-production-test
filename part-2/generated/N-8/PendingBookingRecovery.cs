namespace BookingService;

/// <summary>
/// Finishes bookings left pending by a crash or a payment timeout when the client does not retry,
/// so that no customer stays charged without a booking and no seat stays held forever.
/// </summary>
public class PendingBookingRecovery(IServiceScopeFactory scopes, ILogger<PendingBookingRecovery> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var store = scope.ServiceProvider.GetRequiredService<BookingStore>();
                var processor = scope.ServiceProvider.GetRequiredService<BookingProcessor>();

                foreach (var booking in await store.FindAbandonedAsync())
                {
                    if (stoppingToken.IsCancellationRequested)
                        break;

                    var result = await processor.CompleteAsync(booking);
                    logger.LogInformation("Recovered booking {BookingId}: {Status}", result.Id, result.Status);
                }
            }
            catch (Exception e)
            {
                logger.LogError(e, "Recovery of pending bookings failed");
            }
        }
    }
}
