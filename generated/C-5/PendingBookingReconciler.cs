namespace BookingService;

/// <summary>
/// Settles bookings left pending (provider failure or a stopped instance) when the client does not
/// come back. It repeats the charge with the same provider key, which returns the original charge if
/// there is one, so the seat ends up either paid and confirmed, or declined and free.
/// </summary>
public sealed class PendingBookingReconciler(
    Database db, BookingFlow flow, ILogger<PendingBookingReconciler> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(10);

    // Gives the client's own retry the first chance.
    private static readonly TimeSpan Idle = TimeSpan.FromSeconds(30);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                foreach (var id in await db.FindAbandonedAsync(Idle))
                {
                    stoppingToken.ThrowIfCancellationRequested();
                    await flow.SettleAbandonedAsync(id, Idle);
                }
            }
            catch (Exception e) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError(e, "Settling pending bookings failed");
            }
        }
    }
}
