using Microsoft.Extensions.Options;

namespace BookingService.Bookings;

/// <summary>Periodically resolves bookings that were left reserved or pending a refund.</summary>
public sealed class BookingReconciler(
    IServiceScopeFactory scopes,
    IOptions<BookingOptions> options,
    ILogger<BookingReconciler> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = TimeSpan.FromSeconds(Math.Max(1, options.Value.ReconcileIntervalSeconds));
        using var timer = new PeriodicTimer(interval);

        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    await using var scope = scopes.CreateAsyncScope();
                    var workflow = scope.ServiceProvider.GetRequiredService<BookingWorkflow>();
                    await workflow.ReconcileAsync(stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogError(ex, "Booking reconciliation pass failed; will retry on the next tick.");
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Shutting down.
        }
    }
}
