using Microsoft.Extensions.DependencyInjection;

namespace BookingService.Bookings;

/// <summary>
/// Periodically resumes pending bookings whose client never came back (crash, lost response).
/// Without this, a charge that succeeded but was not confirmed would stay unconfirmed, and its
/// seat would stay held, until the client retried.
/// </summary>
public sealed class BookingReconciler(IServiceScopeFactory scopes, ILogger<BookingReconciler> log) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(15);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);

        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var engine = scope.ServiceProvider.GetRequiredService<BookingEngine>();
                await engine.ResumeStalePendingAsync(batchSize: 20, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                log.LogError(ex, "Booking reconciliation pass failed");
            }
        }
    }
}
