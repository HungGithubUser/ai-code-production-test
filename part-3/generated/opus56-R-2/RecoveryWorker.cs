namespace BookingService;

/// <summary>
/// Finishes bookings that were left pending by a crash or an unreachable payment provider, so that no seat
/// stays held and no customer stays charged without a booking when the client does not come back.
/// Runs on every instance; the lease keeps them from working on the same booking.
/// </summary>
public sealed class RecoveryWorker(
    BookingStore store, BookingProcessor processor, ILogger<RecoveryWorker> logger) : BackgroundService
{
    private const int BatchSize = 10;
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    var claimed = await store.ClaimAbandonedAsync(BatchSize);
                    await Task.WhenAll(claimed.Select(processor.CompleteAsync));
                }
                catch (Exception e)
                {
                    // Whatever was not finished becomes due again when its lease ends.
                    logger.LogError(e, "Recovery of pending bookings failed");
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }
}
