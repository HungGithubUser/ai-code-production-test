namespace BookingService;

public sealed class BookingProcessor(Store store, PaymentClient payments, ILogger<BookingProcessor> logger)
{
    /// <summary>
    /// Drives a booking to its outcome. The result is still pending if the outcome could not be
    /// established; calling again is always safe.
    /// </summary>
    /// <param name="bookingId">The booking to settle.</param>
    /// <param name="wait">How long to wait while another worker is charging this booking.</param>
    public async Task<Booking> CompleteAsync(Guid bookingId, TimeSpan wait)
    {
        var deadline = DateTime.UtcNow + wait;
        while (true)
        {
            var booking = await store.GetAsync(bookingId);
            if (booking.Status != BookingStatus.Pending)
            {
                return booking;
            }

            // Only one worker at a time talks to the provider about a booking, so that two
            // different answers for it can never race each other.
            if (await store.TryClaimAsync(bookingId))
            {
                return await ChargeAsync(booking);
            }

            if (DateTime.UtcNow >= deadline)
            {
                return booking;
            }

            await Task.Delay(100);
        }
    }

    private async Task<Booking> ChargeAsync(Booking booking)
    {
        Charge? charge = null;
        if (booking.AmountCents > 0)
        {
            try
            {
                charge = await payments.ChargeAsync(booking);
            }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "Payment outcome unknown for booking {BookingId}", booking.Id);
                await store.ReleaseAsync(booking.Id);
                return booking;
            }
        }

        var declined = booking.AmountCents > 0 && charge is null;
        await store.SettleAsync(
            booking.Id,
            declined ? BookingStatus.Declined : BookingStatus.Confirmed,
            charge?.ChargeId);
        return await store.GetAsync(booking.Id);
    }
}
