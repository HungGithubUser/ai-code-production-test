namespace BookingService;

/// <summary>
/// Settles bookings whose payment outcome was lost (timeout, provider error, crash, database outage).
/// Paid and still holding a seat: confirm. Never paid: release the seat. Paid after release: refund.
/// </summary>
public class Reconciler(BookingStore store, IServiceScopeFactory scopes, ILogger<Reconciler> logger)
    : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                // A scope per round lets the HTTP client factory rotate its handlers.
                await using var scope = scopes.CreateAsyncScope();
                var payments = scope.ServiceProvider.GetRequiredService<PaymentClient>();

                // Settled in parallel so that no lease runs out while waiting behind slow ones.
                var claimed = await store.ClaimUnsettledAsync();
                await Task.WhenAll(claimed.Select(booking => SettleAsync(booking, payments, stoppingToken)));
            }
            catch (Exception e) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError(e, "Reconciliation round failed");
            }
        }
    }

    private async Task SettleAsync(ClaimedBooking booking, PaymentClient payments, CancellationToken cancellationToken)
    {
        try
        {
            var charges = await payments.FindChargesAsync(booking.Id, cancellationToken);
            var paid = charges.Where(c => c.Status == "succeeded").ToList();

            if (booking.Status == "expired")
            {
                foreach (var charge in paid)
                {
                    await payments.RefundAsync(charge.ChargeId, cancellationToken);
                    logger.LogWarning("Refunded late charge {ChargeId} for booking {BookingId}",
                        charge.ChargeId, booking.Id);
                }

                await store.UnlockAsync(booking.Id, delaySeconds: 300);
                return;
            }

            if (paid.Count > 0)
            {
                await store.ConfirmAsync(booking.Id, paid[0].ChargeId);
                return;
            }

            // A refunded charge means someone already gave the money back: no booking.
            if (booking.Abandoned || charges.Count > 0)
            {
                await store.ExpireAsync(booking.Id);
            }

            await store.UnlockAsync(booking.Id, delaySeconds: 10);
        }
        catch (Exception e) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(e, "Could not settle booking {BookingId}", booking.Id);
            await store.UnlockAsync(booking.Id, delaySeconds: 10);
        }
    }
}
