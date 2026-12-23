namespace BookingService;

/// <summary>
/// Cleans up what requests leave behind: pending bookings whose payment outcome was never saved
/// (timeout, 5xx, crash), and charges that arrive after a booking was given up.
/// It never creates a charge.
/// </summary>
public sealed class Reconciler(BookingStore store, PaymentClient payments, ILogger<Reconciler> logger)
    : BackgroundService
{
    // How long a pending booking without a charge keeps its seat after the last client attempt.
    // Must be far longer than the payment timeout.
    private static readonly TimeSpan AbandonAfter = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                // An item that has started is finished; shutdown is only observed between items.
                if (await store.ClaimDueAsync() is { } due)
                {
                    await ReconcileAsync(due.Id, due.Status);
                    continue;
                }
            }
            catch (Exception e)
            {
                logger.LogError(e, "Reconciliation failed; it will be retried");
            }

            try
            {
                await Task.Delay(PollInterval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private async Task ReconcileAsync(Guid bookingId, string status)
    {
        var charges = await payments.FindChargesAsync(bookingId);
        var paid = charges.Where(c => c.Status == "succeeded").ToList();

        if (status == BookingStatus.Pending)
        {
            if (paid.Count > 0)
                await store.ConfirmAsync(bookingId, paid[0].ChargeId); // the seat is still held
            else
                await store.ExpireAsync(bookingId, AbandonAfter);
            return;
        }

        foreach (var charge in paid)
        {
            logger.LogWarning("Refunding charge {ChargeId}: booking {BookingId} is {Status}",
                charge.ChargeId, bookingId, status);
            await payments.RefundAsync(charge.ChargeId);
        }

        await store.ScheduleWatchAsync(bookingId);
    }
}
