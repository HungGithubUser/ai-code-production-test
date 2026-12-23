namespace BookingService;

/// <summary>
/// Picks up work left behind by timeouts, errors and restarts. Runs in every instance;
/// the database hands each booking to one of them at a time.
/// </summary>
public sealed class Reconciler(IServiceScopeFactory scopes, ILogger<Reconciler> logger) : BackgroundService
{
    private const int BatchSize = 50;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Timing.ReconcileInterval);
        do
        {
            await RunAsync(ResolveNextAsync, stoppingToken);
            await RunAsync(RefundNextAsync, stoppingToken);
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private async Task RunAsync(Func<BookingStore, BookingProcessor, Task<bool>> next, CancellationToken stoppingToken)
    {
        for (var i = 0; i < BatchSize && !stoppingToken.IsCancellationRequested; i++)
        {
            try
            {
                using var scope = scopes.CreateScope();
                var store = scope.ServiceProvider.GetRequiredService<BookingStore>();
                var processor = scope.ServiceProvider.GetRequiredService<BookingProcessor>();
                if (!await next(store, processor))
                {
                    return;
                }
            }
            catch (Exception e)
            {
                // The item stays saved and comes due again when its lease runs out.
                logger.LogError(e, "Reconciliation failed");
            }
        }
    }

    private static async Task<bool> ResolveNextAsync(BookingStore store, BookingProcessor processor)
    {
        var claim = await store.ClaimDueAsync();
        if (claim is null)
        {
            return false;
        }

        await processor.ResolveAsync(claim);
        return true;
    }

    private static async Task<bool> RefundNextAsync(BookingStore store, BookingProcessor processor)
    {
        var booking = await store.ClaimRefundCheckAsync();
        if (booking is null)
        {
            return false;
        }

        await processor.RefundLateChargesAsync(booking);
        return true;
    }
}
