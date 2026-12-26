namespace BookingService;

/// <summary>
/// Completes bookings that were left pending by a crash or a payment provider failure, so that
/// no customer stays charged without a booking and no seat stays held, even if the client never retries.
/// Runs on every instance; leases keep the instances from working on the same booking.
/// </summary>
public sealed class PendingBookingWorker(
    Store store, BookingProcessor processor, ILogger<PendingBookingWorker> logger) : BackgroundService
{
    private static readonly TimeSpan IdleDelay = TimeSpan.FromSeconds(2);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var booking = await store.TryLeaseAbandonedAsync(Guid.NewGuid());
                if (booking is not null)
                {
                    var result = await processor.CompletePaymentAsync(booking);
                    logger.LogInformation(
                        "Recovered booking {BookingId}: attempt {Attempt}, now {Status}",
                        booking.Id, booking.Attempts, result?.Status);
                    continue;
                }
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Recovering pending bookings failed");
            }

            try
            {
                await Task.Delay(IdleDelay, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }
}
