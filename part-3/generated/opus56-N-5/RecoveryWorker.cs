namespace BookingService;

/// <summary>
/// Finishes pending bookings whose client never came back, so that no customer stays charged
/// without a booking. Runs on every instance; leases keep the instances out of each other's way.
/// </summary>
internal sealed class RecoveryWorker(
    BookingStore store, BookingProcessor processor, ILogger<RecoveryWorker> logger) : BackgroundService
{
    private const int Parallelism = 4;
    private static readonly TimeSpan IdleDelay = TimeSpan.FromSeconds(2);

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(Enumerable.Range(0, Parallelism).Select(_ => RunAsync(stoppingToken)));

    private async Task RunAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var booking = await store.TryClaimNextDueAsync(stoppingToken);
                if (booking is not null)
                {
                    var result = await processor.CompleteAsync(booking);
                    logger.LogInformation("Recovery attempt {Attempt} for booking {BookingId}: {Status}",
                        booking.Attempt, booking.Id, result?.Status);
                    continue;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                logger.LogError(e, "Recovery of pending bookings failed; will try again");
            }

            await Task.Delay(IdleDelay, stoppingToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }
}
