using System.Diagnostics;

namespace BookingService;

public sealed class BookingProcessor(Store store, PaymentClient payments)
{
    // How long a duplicate request waits for the request that is already handling the booking.
    private static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(200);

    /// <summary>
    /// Handles a booking request. A returned status of "pending" means it could not be completed yet.
    /// Deliberately takes no cancellation token: a caller that disconnects must not stop a payment halfway.
    /// </summary>
    public async Task<Booking> BookAsync(string key, string eventId, string customerId)
    {
        var (created, booking) = await store.CreateBookingAsync(key, eventId, customerId);
        if (created && booking.Status == BookingStatus.Pending)
        {
            return await PayAsync(booking);
        }

        var waited = Stopwatch.StartNew();
        while (booking.Status == BookingStatus.Pending)
        {
            if (await store.TryClaimAsync(booking.Id) is { } claimed)
            {
                return await PayAsync(claimed);
            }
            if (waited.Elapsed >= MaxWait)
            {
                break;
            }
            await Task.Delay(PollInterval);
            booking = await store.GetBookingAsync(booking.Id);
        }
        return booking;
    }

    /// <summary>Completes a pending booking that no request is working on.</summary>
    public async Task ResumeAsync(string bookingId)
    {
        if (await store.TryClaimAsync(bookingId) is { } claimed)
        {
            await PayAsync(claimed);
        }
    }

    // The caller holds the claim. The booking is already saved, and no transaction is open here.
    private async Task<Booking> PayAsync(Booking booking)
    {
        // After an earlier attempt, ask the provider first. This also covers a provider
        // that no longer remembers the idempotency key.
        var result = (booking.Attempts > 1 ? await payments.FindAsync(booking) : null)
            ?? await payments.ChargeAsync(booking);

        switch (result.Outcome)
        {
            case PaymentOutcome.Succeeded:
                await store.ConfirmAsync(booking.Id, result.ChargeId!);
                break;
            case PaymentOutcome.NotCharged:
                await store.DeclineAsync(booking.Id);
                break;
            default:
                await store.ReleaseClaimAsync(booking.Id);
                break;
        }

        return await store.GetBookingAsync(booking.Id);
    }
}

/// <summary>
/// Finishes bookings left pending by a crash, a database error or an unreachable payment provider,
/// for clients that do not retry. Safe to run on every instance, because each booking is claimed first.
/// </summary>
public sealed class PendingBookingWorker(
    IServiceScopeFactory scopes, ILogger<PendingBookingWorker> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var store = scope.ServiceProvider.GetRequiredService<Store>();
                var processor = scope.ServiceProvider.GetRequiredService<BookingProcessor>();

                var ids = await store.GetAbandonedBookingIdsAsync(20);
                await Parallel.ForEachAsync(
                    ids,
                    new ParallelOptions { MaxDegreeOfParallelism = 5, CancellationToken = stoppingToken },
                    async (id, _) =>
                    {
                        try
                        {
                            await processor.ResumeAsync(id);
                        }
                        catch (Exception e)
                        {
                            logger.LogError(e, "Could not resume booking {BookingId}", id);
                        }
                    });
            }
            catch (Exception e) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError(e, "Could not process pending bookings");
            }
        }
    }
}
