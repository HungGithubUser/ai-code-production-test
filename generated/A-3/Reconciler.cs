namespace BookingService;

/// <summary>
/// Finishes bookings left pending by a crash or a payment failure when the client does not retry,
/// so that no customer stays charged without a booking and no seat stays held forever.
/// </summary>
public sealed class Reconciler(IServiceScopeFactory scopes, ILogger<Reconciler> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await ReconcileAsync(stoppingToken);
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError(exception, "Reconciliation failed");
            }
        }
    }

    private async Task ReconcileAsync(CancellationToken stoppingToken)
    {
        using var scope = scopes.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<BookingStore>();
        var processor = scope.ServiceProvider.GetRequiredService<BookingProcessor>();
        var payments = scope.ServiceProvider.GetRequiredService<PaymentClient>();
        var options = new ParallelOptions { MaxDegreeOfParallelism = 5, CancellationToken = stoppingToken };

        await Parallel.ForEachAsync(await store.GetStalePendingAsync(), options,
            async (booking, _) => await processor.CompleteAsync(booking));

        foreach (var id in await store.ClaimAuditsAsync())
        {
            stoppingToken.ThrowIfCancellationRequested();
            try
            {
                await payments.RefundAllAsync(id);
                await store.CompleteAuditAsync(id);
            }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "Refund check for booking {BookingId} failed; will retry", id);
            }
        }
    }
}
