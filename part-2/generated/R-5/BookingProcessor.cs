using System.Diagnostics;

namespace BookingService;

public enum BookingOutcome
{
    Confirmed,
    SoldOut,
    Declined,
    EventNotFound,
    /// <summary>Not finished; the client should send the same request again.</summary>
    Unavailable
}

public sealed record BookingResult(BookingOutcome Outcome, Booking? Booking = null);

public sealed class BookingProcessor(
    BookingStore store, PaymentClient payments, ILogger<BookingProcessor> logger)
{
    private static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(100);

    public async Task<BookingResult> BookAsync(string idempotencyKey, Guid? eventId, string customerId)
    {
        var waiting = Stopwatch.StartNew();
        var leaseToken = Guid.NewGuid();

        while (true)
        {
            var existing = await store.FindByKeyAsync(idempotencyKey);
            if (existing is not null)
            {
                if (existing.Status != BookingStatus.Pending)
                    return ToResult(existing);

                var acquired = await store.TryAcquireAsync(existing.Id, leaseToken);
                if (acquired is not null)
                    return await SettleAsync(acquired, leaseToken, isNew: false);
            }
            else
            {
                if (eventId is null)
                    return new BookingResult(BookingOutcome.EventNotFound);

                var (outcome, booking) = await store.ReserveAsync(
                    idempotencyKey, eventId.Value, customerId, leaseToken);
                switch (outcome)
                {
                    case ReserveOutcome.Reserved:
                        return await SettleAsync(booking!, leaseToken, isNew: true);
                    case ReserveOutcome.SoldOut:
                        return ToResult(booking!);
                    case ReserveOutcome.EventNotFound:
                        return new BookingResult(BookingOutcome.EventNotFound);
                }
            }

            // Someone else is working on this key or holds the last seats: give them a moment.
            if (waiting.Elapsed > MaxWait)
                return new BookingResult(BookingOutcome.Unavailable);
            await Task.Delay(PollInterval);
        }
    }

    /// <summary>Settles a pending booking that no request is currently working on.</summary>
    public async Task ResumeAsync(Guid bookingId)
    {
        var leaseToken = Guid.NewGuid();
        var booking = await store.TryAcquireAsync(bookingId, leaseToken);
        if (booking is not null)
            await SettleAsync(booking, leaseToken, isNew: false);
    }

    // Deliberately takes no request cancellation token: a client that disconnects
    // must not stop a payment halfway.
    private async Task<BookingResult> SettleAsync(Booking booking, Guid leaseToken, bool isNew)
    {
        var reference = booking.Id.ToString();
        try
        {
            // An earlier attempt may have charged without us recording it. Asking first also
            // protects against the provider having removed an old idempotency key.
            if (!isNew)
            {
                var earlierCharge = await payments.FindSucceededChargeAsync(reference);
                if (earlierCharge is not null)
                    return await ConfirmAsync(booking, earlierCharge);
            }

            var providerKey = $"{booking.Id}:{booking.Attempt}";
            Task<ChargeResult> Charge() => payments.ChargeAsync(
                providerKey, booking.CustomerId, booking.AmountCents, reference);

            var result = await Charge();
            // Repeating the same key is safe, and shows whether the error is the saved answer.
            if (result.Outcome == ChargeOutcome.ServerError)
                result = await Charge();

            switch (result.Outcome)
            {
                case ChargeOutcome.Succeeded:
                    return await ConfirmAsync(booking, result.ChargeId!);

                case ChargeOutcome.Declined:
                    await store.DeclineAsync(booking.Id);
                    return await CurrentResultAsync(booking.Id);

                case ChargeOutcome.ServerError:
                    var charge = await payments.FindSucceededChargeAsync(reference);
                    if (charge is not null)
                        return await ConfirmAsync(booking, charge);
                    // This key will keep returning the error and took no money,
                    // so the next try needs a new one.
                    await store.NextAttemptAsync(booking.Id, leaseToken);
                    break;
            }

            logger.LogWarning("Payment for booking {BookingId} is unresolved", booking.Id);
            return new BookingResult(BookingOutcome.Unavailable);
        }
        catch (Exception e)
        {
            logger.LogError(e, "Could not settle booking {BookingId}", booking.Id);
            return new BookingResult(BookingOutcome.Unavailable);
        }
        finally
        {
            try
            {
                await store.ReleaseAsync(booking.Id, leaseToken);
            }
            catch (Exception e)
            {
                // The lease expires by itself.
                logger.LogWarning(e, "Could not release booking {BookingId}", booking.Id);
            }
        }
    }

    private async Task<BookingResult> ConfirmAsync(Booking booking, string chargeId)
    {
        await store.ConfirmAsync(booking.Id, chargeId);
        return await CurrentResultAsync(booking.Id);
    }

    private async Task<BookingResult> CurrentResultAsync(Guid bookingId) =>
        ToResult((await store.FindByIdAsync(bookingId))!);

    private static BookingResult ToResult(Booking booking) => booking.Status switch
    {
        BookingStatus.Confirmed => new BookingResult(BookingOutcome.Confirmed, booking),
        BookingStatus.Declined => new BookingResult(BookingOutcome.Declined, booking),
        BookingStatus.SoldOut => new BookingResult(BookingOutcome.SoldOut, booking),
        _ => new BookingResult(BookingOutcome.Unavailable, booking)
    };
}
