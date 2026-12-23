namespace BookingService;

public sealed class BookingProcessor(BookingStore store, PaymentClient payments, ILogger<BookingProcessor> logger)
{
    /// <summary>Returns the booking as saved after this attempt, or null for an unknown event.</summary>
    public async Task<Booking?> BookAsync(Guid eventId, string customerId, string idempotencyKey)
    {
        var reservation = await store.ReserveAsync(eventId, customerId, idempotencyKey);
        if (reservation is null)
        {
            return null;
        }

        var (booking, leaseToken) = reservation;
        if (booking.Status != BookingStatus.Pending)
        {
            return booking;
        }

        // A retry of an unfinished booking may continue it, if nobody else is working on it.
        leaseToken ??= await store.TryClaimForChargeAsync(booking.Id);
        if (leaseToken is { } token)
        {
            await ChargeAsync(booking, token);
        }

        return await store.GetBookingAsync(booking.Id);
    }

    /// <summary>Finishes or gives up a booking that was left pending.</summary>
    public async Task ResolveAsync(Claim claim)
    {
        var booking = claim.Booking;
        if (!claim.PastChargeWindow)
        {
            await ChargeAsync(booking, claim.LeaseToken);
            return;
        }

        // Too old to start a charge: only find out what happened.
        IReadOnlyList<Charge> charges;
        try
        {
            charges = await payments.FindChargesAsync(booking.PaymentReference);
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "Could not look up charges for booking {BookingId}", booking.Id);
            await store.DeferAsync(booking.Id, claim.LeaseToken);
            return;
        }

        var paid = charges.FirstOrDefault(c => c.Status == "succeeded");
        if (paid is not null)
        {
            await store.ConfirmAsync(booking.Id, paid.ChargeId);
        }
        else if (claim.MayExpire)
        {
            logger.LogInformation("Booking {BookingId} expired without a charge", booking.Id);
            await store.ExpireAsync(booking.Id, claim.LeaseToken);
        }
        else
        {
            await store.DeferAsync(booking.Id, claim.LeaseToken);
        }
    }

    /// <summary>Refunds money taken for a booking that no longer holds a seat.</summary>
    public async Task RefundLateChargesAsync(Booking booking)
    {
        var charges = await payments.FindChargesAsync(booking.PaymentReference);
        foreach (var charge in charges.Where(c => c.Status == "succeeded"))
        {
            logger.LogWarning("Refunding late charge {ChargeId} for booking {BookingId}", charge.ChargeId, booking.Id);
            await payments.RefundAsync(charge.ChargeId);
        }

        await store.CompleteRefundCheckAsync(booking.Id);
    }

    private async Task ChargeAsync(Booking booking, Guid leaseToken)
    {
        switch (await payments.ChargeAsync(booking))
        {
            case ChargeResult.Succeeded succeeded:
                await store.ConfirmAsync(booking.Id, succeeded.ChargeId);
                break;
            case ChargeResult.Declined:
                await store.DeclineAsync(booking.Id);
                break;
            default:
                await store.DeferAsync(booking.Id, leaseToken);
                break;
        }
    }
}
