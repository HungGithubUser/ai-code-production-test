namespace BookingService;

/// <summary>
/// Picks up bookings left unfinished by timeouts, errors or crashes. Runs in every instance;
/// the lease in the database keeps them off each other's work.
/// </summary>
public sealed class Reconciler(BookingStore store, BookingProcessor processor, ILogger<Reconciler> logger)
    : BackgroundService
{
    private const int BatchSize = 10;
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var claimed = 0;
            try
            {
                var due = await store.ClaimDueAsync(BatchSize);
                claimed = due.Count;
                await Task.WhenAll(due.Select(ReconcileAsync));
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Reconciliation run failed");
            }

            if (claimed < BatchSize)
            {
                try
                {
                    await Task.Delay(Interval, stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
    }

    private async Task ReconcileAsync(Booking booking)
    {
        try
        {
            await processor.ReconcileAsync(booking);
        }
        catch (Exception exception)
        {
            // The lease runs out and the booking is picked up again.
            logger.LogError(exception, "Could not reconcile booking {BookingId}", booking.Id);
        }
    }
}
