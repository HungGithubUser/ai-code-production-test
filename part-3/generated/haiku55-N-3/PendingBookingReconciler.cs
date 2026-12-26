namespace BookingService;

/// <summary>
/// Completes bookings whose request ended before the payment was decided (for example, the instance crashed
/// or the client never retried). Such a booking keeps its seat, so it must be resolved either way.
/// It is completed the same way a client retry would complete it, so it can never be charged twice.
/// </summary>
public sealed class PendingBookingReconciler(IServiceScopeFactory scopes, ILogger<PendingBookingReconciler> log)
    : BackgroundService
{
    // Longer than the provider HTTP timeout (10 s) times the number of provider calls in one completion,
    // so bookings that are still in an active request are not picked up.
    private static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(2);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await CompleteStaleBookingsAsync(stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                log.LogError(ex, "Completing pending bookings failed; will retry");
            }
        }
    }

    private async Task CompleteStaleBookingsAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var repo = scope.ServiceProvider.GetRequiredService<Repository>();
        var workflow = scope.ServiceProvider.GetRequiredService<BookingWorkflow>();

        foreach (var bookingId in await repo.FindStaleProcessingIdsAsync(StaleAfter, 50, ct))
        {
            var booking = await repo.GetBookingAsync(bookingId, ct);
            if (booking is null)
                continue;

            var outcome = await workflow.CompleteAsync(booking, ct);
            log.LogInformation("Completed pending booking {BookingId}: {Outcome}", bookingId, outcome.Kind);
        }
    }
}
