using System.Diagnostics;

namespace BookingService;

public enum BookingOutcome
{
    Confirmed,
    SoldOut,
    Declined,
    EventNotFound,
    NotCompleted,
}

public record BookingResult(BookingOutcome Outcome, Booking? Booking = null);

/// <summary>
/// Books a seat: hold the seat (committed), charge, then record the outcome. When the payment outcome
/// is unknown the booking stays pending; a retry by the client or the reconciliation worker finishes it.
/// </summary>
public sealed class BookingWorkflow(BookingStore store, PaymentProvider payments)
{
    /// <summary>Slightly longer than a lease, so a retry can take over from an instance that crashed.</summary>
    private static readonly TimeSpan MaxWait = BookingStore.LeaseDuration + TimeSpan.FromSeconds(5);

    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan CheckAfterUnknown = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan CheckAfterDecline = TimeSpan.FromMinutes(5);

    public async Task<BookingResult> BookAsync(Guid eventId, string customerId, string idempotencyKey)
    {
        var waited = Stopwatch.StartNew();
        do
        {
            var (booking, claimed) = await store.BeginAsync(eventId, customerId, idempotencyKey);
            if (booking is null)
                return new BookingResult(BookingOutcome.EventNotFound);

            if (claimed)
            {
                var result = await PayAsync(booking);
                if (result is not null)
                    return result;
            }
            else if (booking.Status != BookingStatus.Pending)
            {
                return ToResult(booking);
            }

            // Another request is working on this key: wait for its result.
            await Task.Delay(PollInterval);
        } while (waited.Elapsed < MaxWait);

        return new BookingResult(BookingOutcome.NotCompleted);
    }

    /// <summary>Returns null when the lease was lost and the booking has to be looked at again.</summary>
    private async Task<BookingResult?> PayAsync(Booking booking)
    {
        var charge = await payments.ChargeAsync(booking);

        // An earlier attempt with an unknown outcome may have charged the customer after all.
        if (charge.Outcome == ChargeOutcome.Declined && booking.Attempts > 1)
        {
            var earlier = await payments.FindChargesAsync(booking.Id);
            if (earlier is null)
                charge = new ChargeResult(ChargeOutcome.Unknown);
            else if (earlier.Count > 0)
                charge = new ChargeResult(ChargeOutcome.Succeeded, earlier[0]);
        }

        switch (charge.Outcome)
        {
            case ChargeOutcome.Succeeded:
                return ToResult(await store.SettleChargedAsync(booking.Id, charge.ChargeId!));

            case ChargeOutcome.Declined:
                return await store.CloseUnpaidAsync(booking, BookingStatus.Declined, CheckAfterDecline)
                    ? new BookingResult(BookingOutcome.Declined)
                    : null;

            default:
                await store.ReleaseAsync(booking, CheckAfterUnknown);
                return new BookingResult(BookingOutcome.NotCompleted);
        }
    }

    private static BookingResult ToResult(Booking booking) => booking.Status switch
    {
        BookingStatus.Confirmed => new BookingResult(BookingOutcome.Confirmed, booking),
        BookingStatus.Declined => new BookingResult(BookingOutcome.Declined),
        BookingStatus.SoldOut => new BookingResult(BookingOutcome.SoldOut),
        _ => new BookingResult(BookingOutcome.NotCompleted),
    };
}
