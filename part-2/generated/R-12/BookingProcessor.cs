namespace BookingService;

/// <summary>
/// A booking first takes a seat (pending), then pays, then becomes confirmed or declined.
/// Every step is stored in the database, so any instance can finish what another one started.
/// </summary>
public sealed class BookingProcessor(Database database, PaymentClient payments, ILogger<BookingProcessor> logger)
{
    private static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(200);

    /// <summary>Returns the booking for this key; null or a pending booking means "not completed".</summary>
    public async Task<Booking?> BookAsync(
        string idempotencyKey, string eventId, string customerId, CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + MaxWait;
        var booking = await database.FindByKeyAsync(idempotencyKey);

        while (true)
        {
            // Null here means all free seats are held by payments in progress, so wait for them.
            booking ??= await database.ReserveAsync(idempotencyKey, eventId, customerId);

            if (booking is not null)
            {
                if (booking.State != BookingState.Pending)
                {
                    return booking;
                }
                if (await TrySettleAsync(booking.Id))
                {
                    return await database.FindByKeyAsync(idempotencyKey);
                }
            }

            if (DateTime.UtcNow >= deadline)
            {
                return booking;
            }

            await Task.Delay(PollInterval, cancellationToken);
            booking = await database.FindByKeyAsync(idempotencyKey);
        }
    }

    /// <summary>
    /// Tries once to decide a pending booking. Returns false if someone else is already doing that.
    /// Deliberately not tied to the HTTP request: a client hanging up must not interrupt a payment.
    /// </summary>
    public async Task<bool> TrySettleAsync(string bookingId)
    {
        var token = Guid.NewGuid();
        var booking = await database.TryLeaseAsync(bookingId, token);
        if (booking is null)
        {
            return false;
        }

        try
        {
            // Shorter than the lease, so the lease cannot run out while we are still working.
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
            await SettleAsync(booking, timeout.Token);
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Booking {BookingId} is still pending", bookingId);
        }
        finally
        {
            await database.ReleaseLeaseAsync(bookingId, token);
        }
        return true;
    }

    private async Task SettleAsync(Booking booking, CancellationToken cancellationToken)
    {
        // Always look first. An earlier try may have charged without us recording it, and the
        // provider may since have dropped the idempotency key, so charging again would not be safe.
        var chargeId = await payments.FindSucceededChargeAsync(booking.Id, cancellationToken);
        if (chargeId is not null)
        {
            await database.ConfirmAsync(booking.Id, chargeId);
            return;
        }

        var result = await payments.ChargeAsync(booking, cancellationToken);
        if (result.Outcome == ChargeOutcome.ServerError)
        {
            // Same key again: this is safe, and shows whether the error is a saved one.
            result = await payments.ChargeAsync(booking, cancellationToken);
        }

        switch (result.Outcome)
        {
            case ChargeOutcome.Succeeded:
                await database.ConfirmAsync(booking.Id, result.ChargeId!);
                break;

            case ChargeOutcome.Declined:
                await database.DeclineAsync(booking.Id);
                break;

            case ChargeOutcome.ServerError:
                // A saved error is repeated for this key forever. A request still being processed
                // would get 409 instead, so if there is no charge now, this key will never make one
                // and the next try can safely use a new key.
                chargeId = await payments.FindSucceededChargeAsync(booking.Id, cancellationToken);
                if (chargeId is not null)
                {
                    await database.ConfirmAsync(booking.Id, chargeId);
                }
                else
                {
                    await database.NextPaymentAttemptAsync(booking.Id, booking.PaymentAttempt);
                }
                break;
        }
    }
}
