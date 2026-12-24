namespace BookingService;

/// <summary>
/// Finishes bookings left pending by a crash or a payment provider failure when the client does not
/// come back. Without this a customer could stay charged without a booking, or a seat stay held.
/// </summary>
public class PendingBookingRecovery(
    BookingStore store,
    BookingProcessor processor,
    ILogger<PendingBookingRecovery> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));

        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                var leaseToken = Guid.NewGuid();
                var bookings = await store.ClaimAbandonedAsync(leaseToken);
                await Task.WhenAll(bookings.Select(booking => processor.CompleteAsync(booking, leaseToken)));
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Recovering pending bookings failed");
            }
        }
    }
}
