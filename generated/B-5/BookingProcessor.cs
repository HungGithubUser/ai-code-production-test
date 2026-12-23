namespace BookingService;

internal sealed class BookingProcessor(BookingStore store, PaymentClient payments)
{
    public async Task<Booking> BookAsync(Guid? eventId, string idempotencyKey, string customerId)
    {
        // The pending booking is committed before the provider is called.
        var booking = await store.ReserveAsync(eventId, idempotencyKey, customerId);
        return booking.Status == BookingStatus.Pending ? await CompletePaymentAsync(booking) : booking;
    }

    /// <summary>
    /// Safe to run several times at once for one booking: the provider deduplicates the
    /// charge, and only the first status change of a pending booking takes effect.
    /// No database connection is held during the provider call.
    /// </summary>
    public async Task<Booking> CompletePaymentAsync(Booking booking)
    {
        var outcome = await payments.ChargeAsync(booking);
        switch (outcome.Result)
        {
            case ChargeResult.Succeeded:
                await store.ConfirmAsync(booking.Id, outcome.ChargeId!);
                break;
            case ChargeResult.Declined:
                await store.DeclineAsync(booking.Id);
                break;
        }

        return await store.GetBookingAsync(booking.Id);
    }
}

/// <summary>
/// Finishes bookings left pending by a timeout, a provider error or a crash, also when
/// the client never retries.
/// </summary>
internal sealed class PendingBookingWorker(
    BookingStore store,
    BookingProcessor processor,
    ILogger<PendingBookingWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    var due = await store.ClaimDuePendingAsync(stoppingToken);
                    await Task.WhenAll(due.Select(CompleteAsync));
                }
                catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
                {
                    logger.LogError(exception, "Could not process pending bookings");
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal shutdown.
        }
    }

    private async Task CompleteAsync(Booking booking)
    {
        try
        {
            await processor.CompletePaymentAsync(booking);
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Could not complete booking {BookingId}", booking.Id);
        }
    }
}
