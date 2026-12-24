namespace BookingService;

/// <summary>
/// Finishes what requests left behind (crashes, provider outages, clients that stopped retrying),
/// so that no customer stays charged without a booking and no seat stays held forever.
/// </summary>
public sealed class Reconciler(Store store, IServiceScopeFactory scopes, ILogger<Reconciler> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await SettlePendingAsync(stoppingToken);
                await VerifyDeclinedAsync(stoppingToken);
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Reconciliation failed");
            }
        }
    }

    private async Task SettlePendingAsync(CancellationToken stoppingToken)
    {
        foreach (var id in await store.FindDuePendingAsync())
        {
            stoppingToken.ThrowIfCancellationRequested();
            using var scope = scopes.CreateScope();
            var processor = scope.ServiceProvider.GetRequiredService<BookingProcessor>();
            await processor.CompleteAsync(id, wait: TimeSpan.Zero);
        }
    }

    private async Task VerifyDeclinedAsync(CancellationToken stoppingToken)
    {
        foreach (var id in await store.ClaimDueVerificationsAsync())
        {
            stoppingToken.ThrowIfCancellationRequested();
            using var scope = scopes.CreateScope();
            var payments = scope.ServiceProvider.GetRequiredService<PaymentClient>();
            try
            {
                await payments.RefundAllAsync(id);
                await store.MarkVerifiedAsync(id);
            }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "Could not verify declined booking {BookingId}; will retry", id);
            }
        }
    }
}
