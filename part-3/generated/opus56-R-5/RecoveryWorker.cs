namespace BookingService;

/// <summary>
/// Finishes bookings whose request ended without an outcome (crash, timeout, provider outage), also when
/// the client never retries. Runs in every instance; leases keep the instances from doing the same work.
/// </summary>
public sealed class RecoveryWorker(BookingStore store, BookingProcessor processor, ILogger<RecoveryWorker> logger)
    : BackgroundService
{
    private const int Parallelism = 8;

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(Enumerable.Range(0, Parallelism).Select(_ => RunAsync(stoppingToken)));

    private async Task RunAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var worked = false;
            try
            {
                worked = await ProcessNextAsync();
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Recovery of a booking failed; it is retried when its lease expires");
            }

            if (!worked)
            {
                // The random part spreads the polling.
                var pause = TimeSpan.FromMilliseconds(Random.Shared.Next(3000, 6000));
                await Task.Delay(pause, stoppingToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
    }

    private async Task<bool> ProcessNextAsync()
    {
        var lease = Guid.NewGuid();

        if (await store.ClaimDuePendingAsync(lease) is { } pending)
        {
            await processor.SettleAsync(pending, lease);
            return true;
        }

        if (await store.ClaimDueAuditAsync(lease) is { } audit)
        {
            await processor.AuditAsync(audit, lease);
            return true;
        }

        return false;
    }
}
