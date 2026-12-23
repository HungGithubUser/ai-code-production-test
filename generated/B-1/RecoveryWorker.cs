namespace BookingService;

/// <summary>
/// Finishes bookings left pending by an error, a timeout or a restart, in case the
/// client never retries. Runs on every instance; the lease keeps them apart.
/// </summary>
public sealed class RecoveryWorker(
    Store store, BookingProcessor processor, ILogger<RecoveryWorker> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);
    private const int BatchSize = 20;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                for (var i = 0; i < BatchSize && !stoppingToken.IsCancellationRequested; i++)
                {
                    if (await store.TryClaimStaleAsync() is not { } booking)
                    {
                        break;
                    }

                    var result = await processor.ChargeAsync(booking);
                    logger.LogInformation("Recovered booking {BookingId}: {Status}", result.Id, result.Status);
                }
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Booking recovery failed; it will be tried again");
            }
        }
    }
}
