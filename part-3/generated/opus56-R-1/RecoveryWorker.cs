namespace BookingService;

/// <summary>
/// Finishes pending bookings that no request is working on, for example after a crash or a provider
/// timeout when the client does not come back. Without it a customer could stay charged without a
/// booking, or a seat could stay held. Runs on every instance; claims keep the instances apart.
/// </summary>
public sealed class RecoveryWorker(Store store, BookingProcessor processor, ILogger<RecoveryWorker> logger)
    : BackgroundService
{
    private const int Parallelism = 4;
    private static readonly TimeSpan IdleDelay = TimeSpan.FromSeconds(5);

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(Enumerable.Range(0, Parallelism).Select(_ => RunAsync(stoppingToken)));

    private async Task RunAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                while (!stoppingToken.IsCancellationRequested
                    && await store.TryClaimNextAsync() is { } booking)
                {
                    var result = await processor.ProcessAsync(booking, isNew: false);
                    logger.LogInformation("Recovered booking {BookingId}: {Status}", result.Id, result.Status);
                }
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Recovery of pending bookings failed; trying again later");
            }

            try
            {
                await Task.Delay(IdleDelay, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }
}
