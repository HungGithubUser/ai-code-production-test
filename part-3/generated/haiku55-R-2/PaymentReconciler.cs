namespace BookingService;

/// <summary>
/// Resolves reservations whose client never came back (for example, a charge succeeded but the
/// response was lost). Runs on every instance; the payment steps are idempotent, so overlap is harmless.
/// </summary>
public sealed class PaymentReconciler(IServiceScopeFactory scopeFactory, ILogger<PaymentReconciler> logger)
    : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MinimumAge = TimeSpan.FromMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                using var scope = scopeFactory.CreateScope();
                var repository = scope.ServiceProvider.GetRequiredService<BookingRepository>();
                var workflow = scope.ServiceProvider.GetRequiredService<BookingWorkflow>();

                var pending = await repository.FindStalePendingAsync(MinimumAge, 50, stoppingToken);
                foreach (var booking in pending)
                {
                    try
                    {
                        var resolved = await workflow.CompletePaymentAsync(booking, stoppingToken);
                        logger.LogInformation("Reconciled booking {BookingId}: {State}", resolved.BookingId, resolved.State);
                    }
                    catch (PaymentUnavailableException ex)
                    {
                        logger.LogWarning(ex, "Payment for booking {BookingId} is still unresolved", booking.BookingId);
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Payment reconciliation pass failed");
            }
        }
    }
}
