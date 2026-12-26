namespace BookingService;

/// <summary>
/// Books a seat in three steps: reserve it (committed), charge the customer, record the outcome.
/// A crash or unknown payment outcome leaves the booking pending with its seat held. The next request
/// with the same key, or the <see cref="RecoveryWorker"/>, then repeats the same idempotent charge.
/// </summary>
public class BookingProcessor(Database db, PaymentClient payments)
{
    // Longer than a claim, so a retry can take over from an instance that died.
    private static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(200);

    /// <summary>
    /// Returns the booking recorded for the idempotency key, or null when the event does not exist.
    /// The booking is still pending when its payment could not be completed.
    /// </summary>
    /// <param name="aborted">Only stops waiting for another request; a started payment is always finished.</param>
    public async Task<Booking?> BookAsync(
        Guid eventId, string customerId, string idempotencyKey, CancellationToken aborted)
    {
        var booking = await db.FindBookingAsync(idempotencyKey);
        if (booking is null)
        {
            if (!await db.ReserveAsync(eventId, customerId, idempotencyKey))
            {
                return null;
            }
            booking = await db.FindBookingAsync(idempotencyKey);
        }

        var deadline = DateTime.UtcNow + MaxWait;
        while (booking is { Status: BookingStatus.Pending })
        {
            if (await db.TryClaimAsync(booking.Id) is { } claimed)
            {
                await PayAsync(claimed);
                return await db.FindBookingAsync(idempotencyKey);
            }

            // Another request with this key, or the worker, is paying for the booking: wait for its result.
            if (DateTime.UtcNow >= deadline || aborted.IsCancellationRequested)
            {
                break;
            }
            await Task.Delay(PollInterval, CancellationToken.None);
            booking = await db.FindBookingAsync(idempotencyKey);
        }

        return booking;
    }

    /// <summary>Handles one booking that is due for recovery. Returns false when there is none.</summary>
    public async Task<bool> RecoverNextAsync()
    {
        if (await db.TryClaimDueAsync() is not { } claimed)
        {
            return false;
        }

        if (claimed.Status == BookingStatus.Pending)
        {
            await PayAsync(claimed);
        }
        else
        {
            await RefundAsync(claimed);
        }
        return true;
    }

    private async Task PayAsync(Booking claimed)
    {
        switch (await payments.ChargeAsync(claimed))
        {
            case ChargeOutcome.Succeeded:
                await db.ConfirmAsync(claimed);
                break;
            case ChargeOutcome.Declined:
                await db.DeclineAsync(claimed);
                break;
            default:
                await db.ReleaseAsync(claimed);
                break;
        }
    }

    private async Task RefundAsync(Booking claimed)
    {
        try
        {
            await payments.RefundChargesAsync(claimed);
        }
        catch
        {
            await db.ReleaseAsync(claimed);
            throw;
        }
        await db.FinishRefundCheckAsync(claimed);
    }
}
