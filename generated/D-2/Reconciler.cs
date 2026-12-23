namespace BookingService;

/// <summary>
/// Settles bookings that a request left unresolved (provider error or timeout, crash, database failure).
/// A pending booking that was charged is confirmed, since its seat is still held; one without a charge
/// releases its seat. A charge that appears after the seat was released is refunded.
/// </summary>
public sealed class Reconciler(BookingStore store, PaymentClient payments, ILogger<Reconciler> logger)
    : BackgroundService
{
    /// <summary>How long a pending booking is left alone. Must be well above the payment timeout.</summary>
    public static readonly TimeSpan PendingGrace = TimeSpan.FromSeconds(60);

    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan RetryAfter = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan LateChargeWindow = TimeSpan.FromHours(24);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                foreach (var id in await store.GetDueAsync())
                {
                    if (stoppingToken.IsCancellationRequested)
                        break;
                    await SettleAsync(id);
                }
            }
            catch (Exception e)
            {
                logger.LogError(e, "Reconciliation run failed");
            }
        }
    }

    private async Task SettleAsync(Guid id)
    {
        try
        {
            var status = await store.ClaimAsync(id, RetryAfter);
            if (status == BookingStatus.Pending)
            {
                var charges = await payments.FindSucceededAsync(id);
                if (charges.Count > 0)
                    await store.ConfirmAsync(id, charges[0].ChargeId);
                else
                    await store.ExpireIfAbandonedAsync(id, PendingGrace);
            }
            else if (status == BookingStatus.Expired)
            {
                foreach (var charge in await payments.FindSucceededAsync(id))
                {
                    logger.LogWarning("Refunding charge {ChargeId} of expired booking {BookingId}",
                        charge.ChargeId, id);
                    await payments.RefundAsync(charge.ChargeId);
                }
                await store.ScheduleLateCheckAsync(id, LateChargeWindow);
            }
        }
        catch (Exception e)
        {
            // The claim has already planned a retry; carry on with the other bookings.
            logger.LogWarning(e, "Could not settle booking {BookingId}", id);
        }
    }
}
