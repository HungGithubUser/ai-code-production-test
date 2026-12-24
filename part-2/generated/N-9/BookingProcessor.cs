namespace BookingService;

/// <summary>Takes pending bookings to a final state.</summary>
public sealed class BookingProcessor(BookingStore store, PaymentClient payments, ILogger<BookingProcessor> logger)
{
    private static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Returns the booking in a final state, or null if that could not be reached now. If another
    /// request (on either instance) is settling it, waits for that one instead of charging in parallel.
    /// </summary>
    public async Task<Booking?> ResolveAsync(Booking booking)
    {
        var deadline = DateTime.UtcNow + MaxWait;
        while (booking.Status == BookingStatus.Pending)
        {
            if (await store.TryClaimAsync(booking.Id) is { } claim)
            {
                return await SettleAsync(claim.Booking, claim.Lease);
            }

            if (DateTime.UtcNow >= deadline)
            {
                return null;
            }

            await Task.Delay(200);
            booking = await store.GetAsync(booking.Id);
        }
        return booking;
    }

    /// <summary>One payment attempt. The caller must hold the lease.</summary>
    public async Task<Booking?> SettleAsync(Booking booking, Guid lease)
    {
        try
        {
            if (booking.AmountCents == 0)
            {
                return await store.ConfirmAsync(booking.Id, null);
            }

            // After an earlier attempt, first ask the provider whether the money was already taken.
            if (booking.Attempts > 1
                && (await payments.FindSucceededAsync(booking.Id)).FirstOrDefault() is { } earlier)
            {
                return await store.ConfirmAsync(booking.Id, earlier.ChargeId);
            }

            var charge = await payments.ChargeAsync(booking);
            var result = charge is null
                ? await store.DeclineAsync(booking.Id, lease)
                : await store.ConfirmAsync(booking.Id, charge.ChargeId);
            return result.Status == BookingStatus.Pending ? null : result;
        }
        catch (Exception exception)
        {
            // The outcome is unknown: keep the seat and let a retry or the recovery worker finish.
            logger.LogWarning(exception, "Could not settle booking {BookingId}", booking.Id);
            await store.ReleaseAsync(booking.Id, lease);
            return null;
        }
    }
}
