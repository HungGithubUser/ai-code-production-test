namespace BookingService;

/// <summary>
/// Books in two steps: reserve a seat in the database, then charge. A pending booking is only
/// ever driven forward, always with the same provider idempotency key, until the provider
/// says succeeded or declined. So a seat is never released while a charge might still exist.
/// </summary>
public class BookingFlow(Store store, PaymentClient payments, ILogger<BookingFlow> logger)
{
    // How long a duplicate request waits for the one already in progress.
    private static readonly TimeSpan DuplicateWait = TimeSpan.FromSeconds(15);

    public async Task<IResult> BookAsync(string eventId, string key, string customerId)
    {
        // Deliberately not tied to the request's abort token: once started, a payment is
        // followed through even if the client hangs up.
        var owner = Guid.NewGuid();
        var booking = await store.FindByKeyAsync(key);
        var owned = false;

        if (booking is null)
        {
            (booking, var created) = await store.CreateBookingAsync(key, eventId, customerId, owner);
            owned = created && booking.Status == BookingStatus.Pending;
        }

        var deadline = DateTime.UtcNow + DuplicateWait;
        while (booking.Status == BookingStatus.Pending)
        {
            if (!owned && await store.TryClaimAsync(booking.Id, owner) is { } claimed)
            {
                booking = claimed;
                owned = true;
            }

            if (owned)
            {
                if (await TrySettleAsync(booking, owner) is not { } settled)
                    return Unavailable();
                booking = settled;
                break;
            }

            if (DateTime.UtcNow >= deadline)
                return Unavailable();

            await Task.Delay(200);
            booking = (await store.FindByIdAsync(booking.Id))!;
        }

        return ToResult(booking);
    }

    /// <summary>Settles a booking left pending by a failed request or a stopped instance.</summary>
    public async Task ResumeAsync(string bookingId)
    {
        var owner = Guid.NewGuid();
        if (await store.TryClaimAsync(bookingId, owner) is { } booking)
            await TrySettleAsync(booking, owner);
    }

    /// <summary>Charges for a booking leased to <paramref name="owner"/>; null if it could not be completed.</summary>
    private async Task<Booking?> TrySettleAsync(Booking booking, Guid owner)
    {
        try
        {
            // An earlier attempt may have charged without us hearing about it.
            var chargeId = booking.Attempts > 1
                ? await payments.FindSucceededChargeAsync(booking.Id)
                : null;

            chargeId ??= await payments.ChargeAsync(
                booking.CustomerId, booking.AmountCents, reference: booking.Id, idempotencyKey: booking.Id);

            if (chargeId is null)
                await store.DeclineAsync(booking.Id, owner);
            else
                await store.ConfirmAsync(booking.Id, chargeId);

            var current = await store.FindByIdAsync(booking.Id);
            return current!.Status == BookingStatus.Pending ? null : current;
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Booking {BookingId} could not be completed; it stays pending.", booking.Id);
            try
            {
                await store.ReleaseAsync(booking.Id, owner);
            }
            catch (Exception releaseFailure)
            {
                // The lease expires by itself.
                logger.LogWarning(releaseFailure, "Could not release booking {BookingId}.", booking.Id);
            }
            return null;
        }
    }

    private static IResult Unavailable() =>
        Results.Json(new { error = "booking_not_completed" }, statusCode: StatusCodes.Status503ServiceUnavailable);

    private static IResult ToResult(Booking booking) => booking.Status switch
    {
        BookingStatus.Confirmed => Results.Json(
            new
            {
                bookingId = booking.Id,
                eventId = booking.EventId,
                customerId = booking.CustomerId,
                status = BookingStatus.Confirmed
            },
            statusCode: StatusCodes.Status201Created),
        BookingStatus.Declined => Results.Json(
            new { error = "payment_declined" }, statusCode: StatusCodes.Status402PaymentRequired),
        BookingStatus.SoldOut => Results.Conflict(new { error = "sold_out" }),
        BookingStatus.EventNotFound => Results.NotFound(new { error = "event_not_found" }),
        _ => Unavailable()
    };
}
