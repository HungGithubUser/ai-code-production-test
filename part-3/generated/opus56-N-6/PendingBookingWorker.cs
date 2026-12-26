namespace BookingService;

/// <summary>
/// Completes bookings that were left pending by a crash or a payment provider failure, also when the
/// client never retries. Safe to run on every instance: the lease on a booking prevents double work.
/// </summary>
public class PendingBookingWorker(
    BookingStore store, IServiceScopeFactory scopes, ILogger<PendingBookingWorker> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan UntouchedFor = TimeSpan.FromSeconds(15);
    private const int BatchSize = 50;
    private const int Parallelism = 10;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
                await RunOnceAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal shutdown.
        }
    }

    private async Task RunOnceAsync(CancellationToken stoppingToken)
    {
        try
        {
            var bookings = await store.GetStalePendingAsync(UntouchedFor, BatchSize);
            var options = new ParallelOptions { MaxDegreeOfParallelism = Parallelism, CancellationToken = stoppingToken };
            await Parallel.ForEachAsync(bookings, options, async (booking, _) =>
            {
                await using var scope = scopes.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<BookingProcessor>().TryProcessPaymentAsync(booking);
            });
        }
        catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
        {
            logger.LogError(exception, "Completing pending bookings failed; trying again at the next interval");
        }
    }
}
