namespace BookingService;

/// <summary>
/// Cleans up after attempts that never finished (timeouts, crashes): releases their seats
/// and refunds any money taken for a booking that does not exist.
/// </summary>
public sealed class Reconciler(
    BookingStore store,
    IServiceScopeFactory scopes,
    ILogger<Reconciler> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        do
        {
            try
            {
                await RunOnceAsync(stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError(ex, "Reconciliation failed; will try again");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private async Task RunOnceAsync(CancellationToken stoppingToken)
    {
        await store.CancelAbandonedAsync();

        using var scope = scopes.CreateScope();
        var payments = scope.ServiceProvider.GetRequiredService<PaymentClient>();

        foreach (var bookingId in await store.GetDueChecksAsync())
        {
            try
            {
                await payments.RefundAllAsync(bookingId, stoppingToken);
                await store.CompleteCheckAsync(bookingId);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Could not check charges for booking {BookingId}", bookingId);
                await store.PostponeCheckAsync(bookingId);
            }
        }
    }
}
