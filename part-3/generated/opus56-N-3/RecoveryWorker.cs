namespace BookingService;

/// <summary>
/// Finishes bookings that no request is working on any more, so that a client that never retries does
/// not leave a seat held or a charge without a booking. Runs on every instance; claims keep them apart.
/// </summary>
public class RecoveryWorker(BookingProcessor processor, ILogger<RecoveryWorker> logger) : BackgroundService
{
    private static readonly TimeSpan IdleDelay = TimeSpan.FromSeconds(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (await processor.RecoverNextAsync())
                {
                    continue;
                }
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Recovering a booking failed; it will be tried again");
            }

            await Task.Delay(IdleDelay, stoppingToken);
        }
    }
}
