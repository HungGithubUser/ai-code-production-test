namespace BookingService;

/// Drives a pending booking towards confirmed or declined. Safe to run again after any failure.
public class BookingProcessor(BookingStore store, PaymentClient payments, ILogger<BookingProcessor> logger)
{
    public async Task<bool> TryProcessAsync(Guid bookingId)
    {
        var token = Guid.NewGuid();
        var booking = await store.ClaimAsync(bookingId, token);
        if (booking is null)
        {
            return false;
        }

        await ProcessClaimedAsync(booking, token);
        return true;
    }

    // Deliberately takes no request cancellation token: a client that disconnects must not interrupt a payment.
    public async Task ProcessClaimedAsync(Booking booking, Guid token)
    {
        try
        {
            var reference = booking.Id.ToString("N");

            // Always ask first whether the money was already taken. This covers lost answers, crashes,
            // saved errors and provider keys that have expired.
            var charges = await payments.FindSucceededChargesAsync(reference);
            if (charges.Count > 0)
            {
                await ConfirmAsync(booking, charges[0].ChargeId);
                foreach (var extra in charges.Skip(1))
                {
                    await payments.RefundAsync(extra.ChargeId);
                }

                return;
            }

            var result = await payments.ChargeAsync(
                $"{reference}-{booking.Attempt}", booking.CustomerId!, booking.AmountCents, reference);

            switch (result.Outcome)
            {
                case ChargeOutcome.Succeeded:
                    await ConfirmAsync(booking, result.ChargeId!);
                    break;
                case ChargeOutcome.Declined:
                    await store.DeclineAsync(booking.Id, token);
                    break;
                case ChargeOutcome.ServerError:
                    await store.RecordProviderErrorAsync(booking.Id, token);
                    break;
            }
        }
        catch (Exception exception)
        {
            // The booking stays pending and keeps its seat until the outcome is known.
            logger.LogError(exception, "Could not complete booking {BookingId}", booking.Id);
        }
        finally
        {
            await store.ReleaseAsync(booking.Id, token);
        }
    }

    private async Task ConfirmAsync(Booking booking, string chargeId)
    {
        if (await store.ConfirmAsync(booking.Id, chargeId))
        {
            return;
        }

        // Someone else finished this booking first. Refund our charge unless it is the one that was recorded.
        var current = await store.FindByIdAsync(booking.Id);
        if (current?.ChargeId != chargeId)
        {
            await payments.RefundAsync(chargeId);
        }
    }
}

/// Finishes bookings that no client request is finishing, for example after a crash of an instance.
public class RecoveryWorker(BookingStore store, BookingProcessor processor, ILogger<RecoveryWorker> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                while (!stoppingToken.IsCancellationRequested)
                {
                    var token = Guid.NewGuid();
                    var booking = await store.ClaimDueAsync(token);
                    if (booking is null)
                    {
                        break;
                    }

                    await processor.ProcessClaimedAsync(booking, token);
                }
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Recovery of pending bookings failed");
            }
        }
    }
}
