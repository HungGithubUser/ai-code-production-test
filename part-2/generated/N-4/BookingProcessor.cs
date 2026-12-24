using System.Diagnostics;

namespace BookingService;

public sealed class BookingProcessor(Store store, PaymentClient payments)
{
    private static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(200);

    /// <summary>
    /// Returns the final result for this key, or null if it could not be determined now.
    /// The client then sends the request again.
    /// </summary>
    public async Task<Booking?> BookAsync(string key, string eventIdText, string? customerId)
    {
        Guid? eventId = Guid.TryParse(eventIdText, out var parsed) ? parsed : null;
        var waiting = Stopwatch.StartNew();

        while (true)
        {
            var existing = await store.FindBookingAsync(key);

            if (existing is null)
            {
                if (customerId is null)
                {
                    await store.RecordRejectionAsync(key, eventId, null, BookingStatus.Invalid);
                    continue;
                }

                if (eventId is null)
                {
                    await store.RecordRejectionAsync(key, null, customerId, BookingStatus.NotFound);
                    continue;
                }

                var reservation = await store.ReserveAsync(key, eventId.Value, customerId);
                if (reservation.Claimed is not null)
                {
                    return await ChargeAsync(reservation.Claimed);
                }

                if (!reservation.SeatsHeld)
                {
                    continue; // A result is now stored under this key.
                }
            }
            else if (existing.Status != BookingStatus.Pending)
            {
                return existing;
            }
            else if (await store.TryClaimAsync(key) is { } claimed)
            {
                return await ChargeAsync(claimed);
            }

            // Another payment is in progress, for this key or for the last seats.
            if (waiting.Elapsed > MaxWait)
            {
                return null;
            }

            await Task.Delay(PollInterval);
        }
    }

    /// <summary>Finishes a pending booking. The caller must hold its lease.</summary>
    public async Task<Booking?> ChargeAsync(Booking booking)
    {
        // Pending bookings always have a customer and an amount.
        var result = await payments.ChargeAsync(booking.BookingId, booking.CustomerId!, booking.AmountCents!.Value);

        switch (result.Outcome)
        {
            case ChargeOutcome.Succeeded:
                await store.CompleteAsync(booking.BookingId, BookingStatus.Confirmed, result.ChargeId);
                break;
            case ChargeOutcome.Declined:
                await store.CompleteAsync(booking.BookingId, BookingStatus.Declined, null);
                break;
            default:
                await store.ReleaseAsync(booking.BookingId);
                return null;
        }

        return await store.FindBookingAsync(booking.Key);
    }
}
