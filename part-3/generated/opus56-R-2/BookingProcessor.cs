using System.Diagnostics;

namespace BookingService;

public enum BookOutcome
{
    Confirmed,
    SoldOut,
    Declined,
    UnknownEvent,
    NotCompleted,
}

public sealed record BookResult(BookOutcome Outcome, Booking? Booking = null);

/// <summary>
/// Books in three steps: take a seat (committed), charge, confirm. The seat is committed before the charge,
/// so a crash at any point leaves a pending row from which the booking can be continued.
/// </summary>
public sealed class BookingProcessor(BookingStore store, PaymentClient payments)
{
    private static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(200);

    public async Task<BookResult> BookAsync(Guid eventId, string idempotencyKey, string customerId)
    {
        var waited = Stopwatch.StartNew();

        while (true)
        {
            var booking = await store.FindByKeyAsync(idempotencyKey);
            BookingWork? work;

            if (booking is null)
            {
                (var eventExists, work) = await store.ReserveAsync(eventId, idempotencyKey, customerId);
                if (!eventExists)
                    return new BookResult(BookOutcome.UnknownEvent);
                if (work is null)
                    continue; // the key has a row now; read it
            }
            else if (FinalResult(booking) is { } result)
            {
                return result;
            }
            else if (booking.Status == BookingStatus.Released)
            {
                work = await store.RestartAsync(booking);
                if (work is null)
                    continue;
            }
            else
            {
                work = await store.ClaimAsync(booking.Id);
                if (work is null)
                {
                    // Another request, possibly on the other instance, is working on this key.
                    if (waited.Elapsed > MaxWait)
                        return new BookResult(BookOutcome.NotCompleted);
                    await Task.Delay(PollInterval);
                    continue;
                }
            }

            await CompleteAsync(work);

            booking = await store.FindByKeyAsync(idempotencyKey);
            return (booking is null ? null : FinalResult(booking)) ?? new BookResult(BookOutcome.NotCompleted);
        }
    }

    /// <summary>Settles the payment of a leased booking and records the result.</summary>
    public async Task CompleteAsync(BookingWork work)
    {
        var payment = await payments.SettleAsync(work);
        switch (payment.Outcome)
        {
            case PaymentOutcome.Succeeded:
                await store.ConfirmAsync(work, payment.ChargeId);
                break;
            case PaymentOutcome.Declined:
                await store.GiveUpSeatAsync(work, BookingStatus.Declined);
                break;
            case PaymentOutcome.NotCharged:
                await store.GiveUpSeatAsync(work, BookingStatus.Released);
                break;
            default:
                await store.EndLeaseAsync(work);
                break;
        }
    }

    private static BookResult? FinalResult(Booking booking) => booking.Status switch
    {
        BookingStatus.Confirmed => new BookResult(BookOutcome.Confirmed, booking),
        BookingStatus.Declined => new BookResult(BookOutcome.Declined, booking),
        BookingStatus.SoldOut => new BookResult(BookOutcome.SoldOut, booking),
        _ => null,
    };
}
