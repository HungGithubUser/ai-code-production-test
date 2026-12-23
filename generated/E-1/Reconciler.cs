namespace BookingService;

/// <summary>
/// Cleans up what requests left unfinished (crash, timeout, 5xx). It never charges anyone:
/// a pending booking whose charge succeeded is confirmed; one without a charge that nobody retries
/// is expired and its seat freed; a charge that appears after that is refunded.
/// Safe to run on every instance, because work is claimed through a lease in the database.
/// </summary>
public sealed class Reconciler(
    BookingStore store,
    PaymentClient payments,
    IConfiguration configuration,
    ILogger<Reconciler> logger) : BackgroundService
{
    private readonly TimeSpan _abandonAfter =
        TimeSpan.FromSeconds(configuration.GetValue("Payments:AbandonAfterSeconds", 900));

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                while (!stoppingToken.IsCancellationRequested && await store.TryClaimDueAsync() is { } lease)
                {
                    try
                    {
                        await ReconcileAsync(lease.Booking);
                    }
                    finally
                    {
                        await store.ReleaseAsync(lease);
                    }
                }
            }
            catch (Exception e)
            {
                logger.LogError(e, "Reconciliation failed; will try again");
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private async Task ReconcileAsync(Booking booking)
    {
        if (booking.Status == BookingStatus.Pending && booking.AmountCents == 0)
        {
            await store.ConfirmAsync(booking.Id, chargeId: null);
            return;
        }

        var charges = await payments.FindChargesAsync(booking.Id);
        if (charges is null)
        {
            return; // The claim already scheduled the next attempt.
        }

        var succeeded = charges.Where(c => c.Status == "succeeded").ToList();

        if (booking.Status == BookingStatus.Pending)
        {
            if (succeeded.Count > 0)
            {
                await store.ConfirmAsync(booking.Id, succeeded[0].ChargeId);
            }
            else
            {
                await store.ExpireAsync(booking.Id, _abandonAfter);
            }

            return;
        }

        // Expired or declined: no seat is held, so nothing may stay charged. The refund endpoint
        // takes no idempotency key; the lookup above shows whether an earlier attempt worked.
        var clean = true;
        foreach (var charge in succeeded)
        {
            await store.RecordRefundRequestAsync(booking.Id, charge.ChargeId);
            if (await payments.RefundAsync(charge.ChargeId))
            {
                await store.RecordRefundCompletedAsync(charge.ChargeId);
            }
            else
            {
                clean = false;
            }
        }

        foreach (var charge in charges.Where(c => c.Status == "refunded"))
        {
            await store.RecordRefundCompletedAsync(charge.ChargeId);
        }

        await store.ScheduleWatchAsync(booking.Id, clean);
    }
}
