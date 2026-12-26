namespace BookingService;

/// <summary>
/// Finishes bookings that were left pending by a crash or a payment provider failure, for
/// clients that never retry. Safe to run on every instance, because of the leases.
/// </summary>
public sealed class RecoveryWorker(Store store, BookingProcessor processor, ILogger<RecoveryWorker> logger)
    : BackgroundService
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
                    await RecoverAsync(stoppingToken);
                }
                catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
                {
                    logger.LogError(exception, "Recovering unfinished bookings failed");
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Shutting down.
        }
    }

    private async Task RecoverAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var leaseToken = Guid.NewGuid();
            var bookings = await store.LeaseUnfinishedBookingsAsync(leaseToken, BatchSize, stoppingToken);

            var settled = await Task.WhenAll(bookings.Select(b => processor.SettleAsync(b, leaseToken)));
            foreach (var booking in settled)
            {
                logger.LogInformation("Recovery attempt for booking {BookingId}: {Status}", booking.Id, booking.Status);
            }

            if (bookings.Count < BatchSize)
            {
                return;
            }
        }
    }
}
