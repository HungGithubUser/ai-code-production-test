namespace BookingService;

/// <summary>
/// Drives a pending booking to confirmed or declined. The seat is only given up on a definite
/// decline; while the outcome is unknown the booking stays pending and is tried again.
/// </summary>
public class BookingProcessor(Store store, PaymentClient payments, ILogger<BookingProcessor> logger)
{
    /// <summary>Returns the booking; it is still pending if it could not be completed now.</summary>
    public async Task<Booking> CompleteAsync(string bookingId)
    {
        var owner = Guid.NewGuid();
        var waitUntil = DateTime.UtcNow.AddSeconds(10);

        while (true)
        {
            if (await store.TryClaimAsync(bookingId, owner) is { } claim)
            {
                try
                {
                    // Deliberately not tied to the client's connection: a payment in progress is
                    // finished even if the caller goes away. Must stay well below the lease time.
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                    await ChargeAsync(claim, timeout.Token);
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Could not complete booking {BookingId}", bookingId);
                }
                finally
                {
                    await store.ReleaseAsync(bookingId, owner);
                }

                return await store.GetAsync(bookingId);
            }

            // Another request or instance is working on it; wait for its result.
            var booking = await store.GetAsync(bookingId);
            if (booking.Status != BookingStatus.Pending || DateTime.UtcNow > waitUntil) return booking;
            await Task.Delay(100);
        }
    }

    private async Task ChargeAsync(Claim claim, CancellationToken ct)
    {
        // An earlier attempt may have charged without us learning about it. Looking first also
        // prevents a second charge after the provider has removed an old Idempotency-Key.
        if (claim.ChargeSent && await TryConfirmExistingAsync(claim.BookingId, ct)) return;

        await store.MarkChargeSentAsync(claim.BookingId);
        var result = await payments.ChargeAsync(claim.CustomerId, claim.AmountCents,
            reference: claim.BookingId, idempotencyKey: $"{claim.BookingId}-{claim.Attempt}", ct);

        switch (result.Outcome)
        {
            case ChargeOutcome.Succeeded:
                await store.ConfirmAsync(claim.BookingId, result.ChargeId!);
                break;
            case ChargeOutcome.Declined:
                await store.DeclineAsync(claim.BookingId);
                break;
            case ChargeOutcome.Failed:
                // This key will only ever repeat the error. A new key is safe once we have
                // established that the failed request did not take any money.
                if (!await TryConfirmExistingAsync(claim.BookingId, ct))
                    await store.NextAttemptAsync(claim.BookingId, claim.Attempt);
                break;
            case ChargeOutcome.Unknown:
                // Keep the same key, so that the provider cannot charge twice.
                logger.LogWarning("Payment outcome unknown for booking {BookingId}", claim.BookingId);
                break;
        }
    }

    private async Task<bool> TryConfirmExistingAsync(string bookingId, CancellationToken ct)
    {
        if (await payments.FindSucceededChargeAsync(bookingId, ct) is not { } chargeId) return false;
        await store.ConfirmAsync(bookingId, chargeId);
        return true;
    }
}

/// <summary>
/// Finishes bookings left pending by a crash, a provider outage or a client that stopped
/// retrying, so that no customer stays charged without a booking and no seat stays held.
/// </summary>
public class PendingBookingWorker(Store store, BookingProcessor processor, ILogger<PendingBookingWorker> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                foreach (var bookingId in await store.DueBookingsAsync(stoppingToken))
                {
                    if (stoppingToken.IsCancellationRequested) break;
                    await processor.CompleteAsync(bookingId);
                }
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError(ex, "Processing pending bookings failed");
            }
        }
    }
}
