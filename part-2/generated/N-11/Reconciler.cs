namespace BookingService;

/// <summary>
/// Finishes what requests could not: pending bookings whose client has not retried (provider outage,
/// crashed instance), and checks that a declined booking did not end up charged. Runs on every
/// instance; claiming a booking keeps them from working on the same one.
/// </summary>
public sealed class Reconciler(
    BookingStore store,
    IServiceScopeFactory scopes,
    ILogger<Reconciler> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                await CompletePendingAsync(scope.ServiceProvider.GetRequiredService<BookingProcessor>(), stoppingToken);
                await RefundDeclinedAsync(scope.ServiceProvider.GetRequiredService<PaymentClient>(), stoppingToken);
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError(exception, "Reconciliation failed");
            }
        }
    }

    private async Task CompletePendingAsync(BookingProcessor processor, CancellationToken ct)
    {
        foreach (var id in await store.FindStalePendingAsync(ct))
        {
            ct.ThrowIfCancellationRequested();
            if (await store.TryClaimAsync(id) is { } claim)
                await processor.PayAsync(claim.Booking, claim.Token);
        }
    }

    private async Task RefundDeclinedAsync(PaymentClient payments, CancellationToken ct)
    {
        foreach (var id in await store.FindDueVerificationsAsync(ct))
        {
            try
            {
                await payments.RefundAllAsync(id, ct);
                await store.CompleteVerificationAsync(id);
            }
            catch (Exception exception) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(exception, "Could not verify charges for booking {BookingId}", id);
                await store.PostponeVerificationAsync(id);
            }
        }
    }
}
