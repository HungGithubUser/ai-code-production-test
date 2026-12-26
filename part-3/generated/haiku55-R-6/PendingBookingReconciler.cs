namespace BookingService;

/// <summary>
/// Resolves bookings that stayed pending because the payment outcome was unknown and the client
/// did not come back. Runs on every instance; this is safe because the provider deduplicates by key.
/// </summary>
public sealed class PendingBookingReconciler(
    IServiceScopeFactory scopes,
    ILogger<PendingBookingReconciler> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    await ReconcileOnceAsync(stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogError(ex, "Reconciling pending bookings failed; will retry.");
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Host is shutting down.
        }
    }

    private async Task ReconcileOnceAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<BookingStore>();
        var workflow = scope.ServiceProvider.GetRequiredService<BookingWorkflow>();

        foreach (var booking in await store.FindStalePendingAsync(50, ct))
        {
            var result = await workflow.ResumePendingAsync(booking, ct);
            logger.LogInformation("Pending booking {BookingId} resolved as {Outcome}.", booking.BookingId, result.Outcome);
        }
    }
}
