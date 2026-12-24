namespace BookingService;

/// <summary>
/// Finishes pending bookings whose client stopped retrying or whose instance died, so that no
/// customer stays charged without a booking and no seat stays held forever.
/// </summary>
public sealed class Reconciler(Database database, BookingProcessor processor, ILogger<Reconciler> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                foreach (var bookingId in await database.FindStalledAsync(stoppingToken))
                {
                    stoppingToken.ThrowIfCancellationRequested();
                    await processor.TrySettleAsync(bookingId);
                }
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError(exception, "Reconciliation failed; it will run again");
            }
        }
    }
}
