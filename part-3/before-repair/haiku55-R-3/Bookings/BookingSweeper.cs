namespace BookingService.Bookings;

/// <summary>
/// Resumes pending bookings that nobody is working on (client gave up, instance crashed, or the
/// provider was unavailable). Each one is claimed through its lease, so the two instances never
/// work on the same booking at the same time.
/// </summary>
public sealed class BookingSweeper(BookingCoordinator coordinator, ILogger<BookingSweeper> log) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(10);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                foreach (var bookingId in await coordinator.ListStalePendingAsync(stoppingToken))
                {
                    try
                    {
                        await coordinator.ResumePendingAsync(bookingId, stoppingToken);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        log.LogError(ex, "Failed to resume pending booking {BookingId}.", bookingId);
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogError(ex, "Pending booking sweep failed.");
            }

            await Task.Delay(Interval, stoppingToken);
        }
    }
}
