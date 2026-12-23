namespace BookingService;

/// <summary>
/// Settles bookings whose payment outcome was never recorded (provider timeout, crash, database
/// failure). A charged, still reserved booking is confirmed; an uncharged one gives up its seat;
/// a charge that shows up after the seat was given up is refunded.
/// </summary>
public class Reconciler(BookingStore store, IServiceScopeFactory scopes, ILogger<Reconciler> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                foreach (var booking in await store.GetDueAsync(stoppingToken))
                {
                    await SettleAsync(booking, stoppingToken);
                }
            }
            catch (Exception e) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError(e, "Reconciliation failed");
            }
        }
    }

    private async Task SettleAsync(DueBooking booking, CancellationToken ct)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var payments = scope.ServiceProvider.GetRequiredService<PaymentClient>();

            var charges = await payments.FindChargesAsync(booking.Id, ct);
            var paid = charges.Where(c => c.Status == "succeeded").ToList();

            if (booking.Status == BookingStatus.Pending)
            {
                if (paid.Count > 0)
                {
                    await store.TryConfirmAsync(booking.Id);
                }
                else
                {
                    await store.AbandonAsync(booking.Id);
                }
            }
            else if (booking.Status == BookingStatus.Abandoned)
            {
                foreach (var charge in paid)
                {
                    await payments.RefundAsync(charge.ChargeId, ct);
                    logger.LogWarning("Refunded late charge {ChargeId} of booking {BookingId}",
                        charge.ChargeId, booking.Id);
                }

                await store.ScheduleLateChargeCheckAsync(booking.Id);
            }
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(e, "Could not settle booking {BookingId}", booking.Id);
            await store.PostponeCheckAsync(booking.Id);
        }
    }
}
