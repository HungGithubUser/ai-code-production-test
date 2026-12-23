using System.Text.Json;

namespace BookingService;

/// <summary>
/// Drives a pending booking to confirmed or declined.
///
/// The seat is held before the customer is charged, so a successful charge always has a seat.
/// The booking id is the provider's idempotency key and reference, so repeating a step after a
/// timeout, error or crash cannot charge twice. While the outcome is unknown the booking stays
/// pending and keeps its seat.
/// </summary>
public sealed class BookingProcessor(BookingStore store, PaymentClient payments, ILogger<BookingProcessor> logger)
{
    // Must be comfortably longer than the calls made under the lease (two calls of 10 s at most).
    private static readonly TimeSpan Lease = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(12);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(150);

    /// <summary>
    /// Completes the booking, or waits for whoever is completing it. Deliberately not tied to the
    /// client's connection: a client hanging up must not interrupt a payment.
    /// The result is still pending if the outcome could not be determined.
    /// </summary>
    public async Task<Booking> CompleteAsync(Booking booking)
    {
        var started = TimeProvider.System.GetTimestamp();
        while (booking.Status == BookingStatus.Pending)
        {
            if (await TryAttemptAsync(booking))
            {
                return await store.GetBookingAsync(booking.Id);
            }

            if (TimeProvider.System.GetElapsedTime(started) > MaxWait)
            {
                break;
            }

            await Task.Delay(PollInterval);
            booking = await store.GetBookingAsync(booking.Id);
        }

        return booking;
    }

    /// <summary>Makes one payment attempt if nobody else is making one. False if it could not claim.</summary>
    public async Task<bool> TryAttemptAsync(Booking booking)
    {
        var token = Guid.NewGuid();
        var attempt = await store.TryClaimAsync(booking.Id, token, Lease);
        if (attempt is null)
        {
            return false;
        }

        try
        {
            var reference = booking.Id.ToString();

            // After an earlier attempt, first ask whether that one already took the money.
            var outcome = attempt > 1 && await payments.HasSucceededChargeAsync(reference)
                ? ChargeOutcome.Succeeded
                : await payments.ChargeAsync(booking.CustomerId, booking.AmountCents, reference, reference);

            await store.SettleAsync(booking.Id,
                outcome == ChargeOutcome.Succeeded ? BookingStatus.Confirmed : BookingStatus.Declined);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException
                                      or JsonException or PaymentUnavailableException)
        {
            logger.LogWarning(e, "Payment outcome unknown for booking {BookingId}; it stays pending", booking.Id);
        }
        finally
        {
            // Does nothing if the booking was settled above.
            await store.ReleaseAsync(booking.Id, token);
        }

        return true;
    }
}
