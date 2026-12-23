namespace BookingService;

/// <summary>
/// Finishes bookings whose payment outcome is unknown (timeout, provider error, crashed instance) when the
/// client does not retry. Repeating the charge with the same idempotency key returns the original charge
/// if there was one, so the booking ends as confirmed or declined and nobody pays without a seat.
/// </summary>
public sealed class PaymentRecoveryService(
    BookingStore store, BookingProcessor processor, ILogger<PaymentRecoveryService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                var due = await store.ClaimDueAsync(limit: 10);
                await Task.WhenAll(due.Select(processor.ChargeAsync));
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Payment recovery failed; it will be tried again");
            }
        }
    }
}
