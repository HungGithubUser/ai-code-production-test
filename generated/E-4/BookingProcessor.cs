using System.Diagnostics;

namespace BookingService;

public sealed class BookingProcessor(
    BookingStore store,
    IServiceScopeFactory scopes,
    ILogger<BookingProcessor> logger)
{
    /// <summary>
    /// Charges a pending booking and saves the result. The caller must hold the booking's lease.
    /// No database connection or transaction is open during the payment call.
    /// </summary>
    public async Task<Booking> AttemptAsync(Booking booking)
    {
        ChargeResult result;
        await using (var scope = scopes.CreateAsyncScope())
        {
            var payments = scope.ServiceProvider.GetRequiredService<PaymentClient>();
            result = await payments.ChargeAsync(booking);
        }

        switch (result)
        {
            case ChargeResult.Succeeded succeeded:
                await store.ConfirmAsync(booking.Id, succeeded.ChargeId);
                break;
            case ChargeResult.Declined:
                await store.DeclineAsync(booking.Id);
                break;
            case ChargeResult.Unknown unknown:
                logger.LogWarning("Payment outcome unknown for booking {BookingId}: {Reason}", booking.Id, unknown.Reason);
                await store.DeferAsync(booking.Id);
                break;
        }

        return await store.GetAsync(booking.Id);
    }

    /// <summary>Waits while someone else is working on the booking. It may still be pending afterwards.</summary>
    public async Task<Booking> WaitForOutcomeAsync(Guid bookingId)
    {
        var limit = PaymentClient.Timeout + TimeSpan.FromSeconds(2);
        var started = Stopwatch.GetTimestamp();
        while (true)
        {
            var booking = await store.GetAsync(bookingId);
            if (booking.Status != BookingStatus.Pending || !booking.LeaseHeld || Stopwatch.GetElapsedTime(started) > limit)
            {
                return booking;
            }

            await Task.Delay(200);
        }
    }
}

/// <summary>
/// Finishes bookings left pending by a timeout, a payment error, a database error or a crash.
/// It sends the same charge with the same idempotency key until the provider gives a definite answer.
/// </summary>
public sealed class RecoveryWorker(
    BookingStore store,
    BookingProcessor processor,
    ILogger<RecoveryWorker> logger) : BackgroundService
{
    private const int BatchSize = 10;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var due = await store.ClaimDueAsync(BatchSize);
                await Task.WhenAll(due.Select(booking => processor.AttemptAsync(booking)));
                if (due.Count == BatchSize)
                {
                    continue;
                }
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Recovery pass failed");
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }
}
