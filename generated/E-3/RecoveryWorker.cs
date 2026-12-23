namespace BookingService;

/// <summary>
/// Finishes what requests could not: confirms paid bookings whose answer was lost, frees the seats of
/// abandoned ones, and refunds charges that arrive for bookings without a seat. It never charges anyone.
/// </summary>
public sealed class RecoveryWorker(
    Store store,
    PaymentClient payments,
    IConfiguration configuration,
    ILogger<RecoveryWorker> logger) : BackgroundService
{
    private readonly TimeSpan _abandonAfter =
        TimeSpan.FromSeconds(configuration.GetValue("Recovery:AbandonAfterSeconds", 120));

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    while (!stoppingToken.IsCancellationRequested)
                    {
                        var token = Guid.NewGuid();
                        var due = await store.ClaimDueAsync(token, _abandonAfter);
                        if (due is null)
                        {
                            break;
                        }
                        await RecoverAsync(due, token);
                    }
                }
                catch (Exception e)
                {
                    logger.LogError(e, "Recovery pass failed");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Shutting down.
        }
    }

    private async Task RecoverAsync(DueBooking due, Guid token)
    {
        var booking = due.Booking;
        try
        {
            var charges = await payments.FindAsync(booking.PaymentReference);
            var paid = charges.Where(c => c.Status == "succeeded").ToList();

            if (booking.Status == BookingStatus.Pending)
            {
                if (paid.Count > 0)
                {
                    await store.ConfirmAsync(booking.Id, paid[0].ChargeId);
                }
                else if (charges.Count > 0 || due.Abandoned)
                {
                    await store.ExpireAsync(booking.Id);
                }
            }
            else
            {
                foreach (var charge in paid)
                {
                    await payments.RefundAsync(charge.ChargeId);
                    await store.RecordRefundAsync(booking.Id, charge.ChargeId);
                    logger.LogWarning("Refunded charge {ChargeId} of booking {BookingId}", charge.ChargeId, booking.Id);
                }
                if (due.RecheckOver)
                {
                    await store.StopCheckingAsync(booking.Id, token);
                }
            }
        }
        catch (Exception e)
        {
            // The booking stays due and is picked up again later.
            logger.LogWarning(e, "Could not recover booking {BookingId}", booking.Id);
        }
        finally
        {
            await store.ReleaseAsync(booking.Id, token);
        }
    }
}
