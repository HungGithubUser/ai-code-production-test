using System.Diagnostics;

namespace BookingService;

public sealed class BookingProcessor(Database db, PaymentClient payments)
{
    /// <summary>How long one worker owns a pending booking. Longer than the payment timeout.</summary>
    public const int LeaseSeconds = 30;

    private static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(12);

    /// <summary>
    /// Returns the booking recorded for the key, in its final status. Returns a pending booking
    /// or null when it could not be completed now and the client should retry.
    /// </summary>
    public async Task<Booking?> BookAsync(string key, string eventId, string customerId)
    {
        var started = Stopwatch.GetTimestamp();
        var delay = TimeSpan.FromMilliseconds(50);

        while (true)
        {
            var booking = await db.FindByKeyAsync(key);
            var ownsLease = false;

            if (booking is null)
            {
                (booking, ownsLease) = await db.ReserveAsync(key, eventId, customerId, LeaseSeconds);
            }

            if (booking is not null)
            {
                if (booking.Status != BookingStatus.Pending)
                {
                    return booking;
                }

                if (ownsLease || await db.TryClaimAsync(booking.Id, LeaseSeconds))
                {
                    await PayAsync(booking);
                    return await db.FindByKeyAsync(key);
                }
            }

            // Someone else is paying: either for this key, or for the last free seats.
            if (Stopwatch.GetElapsedTime(started) > MaxWait)
            {
                return booking;
            }

            await Task.Delay(delay);
            delay = TimeSpan.FromMilliseconds(Math.Min(delay.TotalMilliseconds * 2, 500));
        }
    }

    /// <summary>Charges a pending booking whose lease the caller holds.</summary>
    public async Task PayAsync(Booking booking)
    {
        // A free workshop has nothing to charge.
        var result = booking.AmountCents == 0
            ? new ChargeResult(ChargeOutcome.Succeeded)
            : await payments.ChargeAsync(booking);

        switch (result.Outcome)
        {
            case ChargeOutcome.Succeeded:
                await db.CompleteAsync(booking.Id, BookingStatus.Confirmed, result.ChargeId);
                break;
            case ChargeOutcome.Declined:
                await db.CompleteAsync(booking.Id, BookingStatus.Declined, null);
                break;
            default:
                // Keep the seat: the money may have been taken. A retry or the reconciler settles it.
                await db.ReleaseLeaseAsync(booking.Id);
                break;
        }
    }
}
