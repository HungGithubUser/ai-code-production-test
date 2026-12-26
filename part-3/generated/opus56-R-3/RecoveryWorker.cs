namespace BookingService;

/// <summary>
/// Settles bookings left pending by a crash or an unreachable provider, so that no customer stays charged
/// without a booking and no seat stays held, even when the client never retries. Runs on every instance;
/// the lease on a booking keeps the instances from working on the same one.
/// </summary>
public class RecoveryWorker(Store store, BookingProcessor processor, ILogger<RecoveryWorker> logger)
    : BackgroundService
{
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
                    var abandoned = await store.FindAbandonedAsync(limit: 50);
                    await Parallel.ForEachAsync(
                        abandoned,
                        new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = stoppingToken },
                        async (bookingId, ct) => await RecoverAsync(bookingId, ct));
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    logger.LogError(e, "Looking for unresolved bookings failed");
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Shutting down.
        }
    }

    private async Task RecoverAsync(Guid bookingId, CancellationToken stoppingToken)
    {
        try
        {
            if (await store.TryClaimAbandonedAsync(bookingId) is not { } claim)
                return;

            using var budget = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            budget.CancelAfter(BookingProcessor.TimeBudget);
            var booking = await processor.SettleAsync(claim, budget.Token);
            logger.LogInformation("Recovered booking {BookingId}: {Status}", bookingId, booking.Status);
        }
        catch (Exception e)
        {
            logger.LogError(e, "Recovering booking {BookingId} failed", bookingId);
        }
    }
}
