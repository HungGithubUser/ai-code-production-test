namespace BookingService;

/// <summary>
/// Finishes bookings left pending by a crash or an unanswered payment call, for clients that never retry.
/// Repeating the charge with the same key either returns the earlier charge or makes the one that
/// was never made, so a charged customer always ends up with the booking.
/// </summary>
public sealed class Reconciler(Database db, IServiceScopeFactory scopes, ILogger<Reconciler> logger) : BackgroundService
{
    private const int IdleSeconds = 10;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                var bookings = await db.ClaimAbandonedAsync(IdleSeconds, BookingProcessor.LeaseSeconds, limit: 10);
                await Task.WhenAll(bookings.Select(async booking =>
                {
                    using var scope = scopes.CreateScope();
                    await scope.ServiceProvider.GetRequiredService<BookingProcessor>().PayAsync(booking);
                }));
            }
            catch (Exception e)
            {
                logger.LogError(e, "Reconciliation failed; will try again");
            }
        }
    }
}
