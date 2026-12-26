namespace BookingService;

/// <summary>
/// Finishes bookings whose payment outcome was left open (crash, timeout) when the client does not retry.
/// It only looks at what the provider has recorded and never starts a charge itself:
/// charged and seat available: confirm; charged without a booking: refund; not charged: free the seat.
/// Runs on every instance; the lease keeps instances off each other's bookings.
/// </summary>
public sealed class ReconciliationWorker(
    BookingStore store,
    PaymentProvider payments,
    ILogger<ReconciliationWorker> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan FinalCheckDelay = TimeSpan.FromHours(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                while (!stoppingToken.IsCancellationRequested
                    && await store.ClaimDueCheckAsync() is { } booking)
                {
                    await CheckAsync(booking);
                }
            }
            catch (Exception e)
            {
                logger.LogError(e, "Reconciliation failed; trying again");
            }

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

    private async Task CheckAsync(Booking booking)
    {
        var charges = await payments.FindChargesAsync(booking.Id);
        if (charges is null)
        {
            await store.ReleaseAsync(booking, RetryDelay);
            return;
        }

        if (charges.Count > 0)
        {
            var settled = await store.SettleChargedAsync(booking.Id, charges[0]);
            if (settled.Status == BookingStatus.Confirmed)
            {
                logger.LogInformation("Confirmed booking {BookingId} from its recorded charge", booking.Id);
                return;
            }

            foreach (var chargeId in charges)
            {
                if (!await payments.RefundAsync(chargeId))
                {
                    await store.ReleaseAsync(booking, RetryDelay);
                    return;
                }

                logger.LogInformation("Refunded charge {ChargeId}: booking {BookingId} is {Status}",
                    chargeId, booking.Id, settled.Status);
            }

            await store.FinishCheckAsync(booking);
            return;
        }

        if (booking.Status != BookingStatus.Pending)
        {
            await store.FinishCheckAsync(booking);
        }
        else if (booking.HoldExpired)
        {
            // A later retry with the same key may still try to get a seat again.
            if (await store.CloseUnpaidAsync(booking, BookingStatus.Unreserved, FinalCheckDelay))
                logger.LogInformation("Freed the seat of unpaid booking {BookingId}", booking.Id);
        }
        else
        {
            await store.ReleaseAsync(booking, RetryDelay);
        }
    }
}
