using System.Diagnostics;

namespace BookingService;

/// <summary>Moves bookings forward. Every method that calls the provider requires the booking's lease.</summary>
public sealed class BookingProcessor(BookingStore store, PaymentProvider payments, ILogger<BookingProcessor> logger)
{
    private static readonly TimeSpan MaxWaitForOtherAttempt = TimeSpan.FromSeconds(12);

    /// <summary>
    /// Serves a booking request. Returns null for an unknown event. A result that is still pending means
    /// the outcome is not known yet.
    /// </summary>
    public async Task<Booking?> BookAsync(Guid eventId, string customerId, string idempotencyKey)
    {
        var reservation = await store.ReserveAsync(eventId, customerId, idempotencyKey);
        if (reservation is null)
        {
            return null;
        }
        var (booking, claimed) = reservation.Value;

        var waited = Stopwatch.StartNew();
        while (booking.Status == BookingStatus.Pending)
        {
            if (claimed || await store.TryClaimAsync(booking.Id))
            {
                await ChargeAsync(booking);
                return await store.GetBookingAsync(booking.Id);
            }

            // Another request or instance is on it; wait so that duplicates get the same answer.
            if (waited.Elapsed >= MaxWaitForOtherAttempt)
            {
                break;
            }
            await Task.Delay(200);
            booking = await store.GetBookingAsync(booking.Id);
        }
        return booking;
    }

    /// <summary>Finishes or undoes what a request left behind.</summary>
    public async Task ReconcileAsync(Booking booking)
    {
        var charges = await payments.FindChargesAsync(booking.Id);
        if (charges is null)
        {
            await store.DeferAsync(booking.Id);
            return;
        }

        if (booking.Status == BookingStatus.Pending)
        {
            await SettlePendingAsync(booking, charges);
        }
        else if (booking.Status is BookingStatus.Declined or BookingStatus.Cancelled)
        {
            await RefundLateChargesAsync(booking, charges);
        }
    }

    private async Task ChargeAsync(Booking booking)
    {
        var outcome = await payments.ChargeAsync(booking);
        switch (outcome.Result)
        {
            case ChargeResult.Succeeded:
                await store.ConfirmAsync(booking.Id, outcome.ChargeId!);
                break;
            case ChargeResult.Declined:
                await store.ReleaseAsync(booking.Id, BookingStatus.Declined);
                break;
            default:
                await store.DeferAsync(booking.Id);
                break;
        }
    }

    // Never charges: the customer may have given up long ago.
    private async Task SettlePendingAsync(Booking booking, IReadOnlyList<Charge> charges)
    {
        var paid = charges.FirstOrDefault(charge => charge.Status == "succeeded");
        if (paid is not null)
        {
            await store.ConfirmAsync(booking.Id, paid.ChargeId);
        }
        else if (charges.Count > 0 || booking.Expired)
        {
            await store.ReleaseAsync(booking.Id, BookingStatus.Cancelled);
        }
        else
        {
            await store.DeferAsync(booking.Id);
        }
    }

    private async Task RefundLateChargesAsync(Booking booking, IReadOnlyList<Charge> charges)
    {
        foreach (var charge in charges.Where(charge => charge.Status == "succeeded"))
        {
            logger.LogWarning("Refunding charge {ChargeId}: booking {BookingId} is {Status}",
                charge.ChargeId, booking.Id, booking.Status);
            await store.RecordRefundIntentAsync(booking.Id, charge.ChargeId);
            if (!await payments.RefundAsync(charge.ChargeId))
            {
                // The next lookup shows whether the refund happened after all.
                await store.DeferAsync(booking.Id);
                return;
            }
            await store.RecordRefundedAsync(booking.Id);
        }
        await store.ScheduleLateChargeCheckAsync(booking.Id);
    }
}
