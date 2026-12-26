namespace BookingService;

/// <summary>Periodically resolves stale reservations and refunds charges of expired bookings.</summary>
public sealed class StaleBookingSweeper(IServiceScopeFactory scopes, ILogger<StaleBookingSweeper> logger)
    : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        do
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var workflow = scope.ServiceProvider.GetRequiredService<BookingWorkflow>();
                await workflow.SweepAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Booking sweep failed; will retry");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
