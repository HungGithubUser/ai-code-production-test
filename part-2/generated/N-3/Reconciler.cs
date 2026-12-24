namespace BookingService;

/// <summary>
/// Finishes bookings left pending by a timeout or a crash, even if the client never retries.
/// Repeating the charge with the same key yields the definitive answer: the booking is then either
/// confirmed or declined, so no customer stays charged without a booking.
/// </summary>
public class Reconciler(IServiceScopeFactory scopes, BookingStore store, ILogger<Reconciler> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await FinishPendingAsync(stoppingToken);
                await RefundAsync(stoppingToken);
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError(exception, "Reconciliation failed");
            }
        }
    }

    private async Task FinishPendingAsync(CancellationToken stoppingToken)
    {
        var options = new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = stoppingToken };
        await Parallel.ForEachAsync(await store.GetStalePendingAsync(), options, async (id, _) =>
        {
            using var scope = scopes.CreateScope();
            var processor = scope.ServiceProvider.GetRequiredService<BookingProcessor>();
            if (await store.ClaimAsync(id) is { } claim)
                await processor.ChargeAsync(claim);
        });
    }

    private async Task RefundAsync(CancellationToken stoppingToken)
    {
        foreach (var id in await store.GetDueRefundChecksAsync())
        {
            stoppingToken.ThrowIfCancellationRequested();
            using var scope = scopes.CreateScope();
            try
            {
                await scope.ServiceProvider.GetRequiredService<PaymentProvider>().RefundAllAsync(id);
                await store.SetRefundCheckAsync(id, null);
            }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "Refund check for booking {BookingId} failed; will retry", id);
                await store.SetRefundCheckAsync(id, TimeSpan.FromMinutes(1));
            }
        }
    }
}
