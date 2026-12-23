using System.Diagnostics;

namespace BookingService;

public enum BookingOutcome { Confirmed, SoldOut, Declined, EventNotFound, Incomplete }

public record BookingResult(BookingOutcome Outcome, Guid BookingId = default);

public class BookingProcessor(BookingStore store, PaymentClient payments)
{
    private static readonly TimeSpan MaxWaitForOtherRequest = TimeSpan.FromSeconds(25);

    // Deliberately takes no request cancellation token: once a seat is reserved, a client
    // that disconnects must not interrupt the payment or the recording of its result.
    public async Task<BookingResult> BookAsync(Guid eventId, string customerId, string idempotencyKey)
    {
        var waiting = Stopwatch.StartNew();
        while (true)
        {
            var reservation = await store.ReserveAsync(eventId, customerId, idempotencyKey);
            switch (reservation.Kind)
            {
                case ReservationKind.EventNotFound:
                    return new(BookingOutcome.EventNotFound);
                case ReservationKind.SoldOut:
                    return new(BookingOutcome.SoldOut);
            }

            var booking = reservation.Booking!;
            if (booking.Status == BookingStatus.Confirmed)
            {
                return new(BookingOutcome.Confirmed, booking.Id);
            }

            if (booking.Status == BookingStatus.Declined)
            {
                return new(BookingOutcome.Declined);
            }

            // Pending. Only the request holding the claim may talk to the payment provider.
            if (reservation.Kind == ReservationKind.Created || await store.TryClaimAsync(booking.Id))
            {
                return await PayAsync(booking, customerId);
            }

            // A request with the same key is in progress: wait for its result.
            if (waiting.Elapsed > MaxWaitForOtherRequest)
            {
                return new(BookingOutcome.Incomplete);
            }

            await Task.Delay(TimeSpan.FromMilliseconds(200));
        }
    }

    private async Task<BookingResult> PayAsync(Booking booking, string customerId)
    {
        var charge = await payments.ChargeAsync(booking.Id, customerId, booking.AmountCents);
        switch (charge)
        {
            case ChargeResult.Succeeded:
                // Fails only if the reservation expired in the meantime; the reconciler then refunds.
                return await store.TryConfirmAsync(booking.Id)
                    ? new(BookingOutcome.Confirmed, booking.Id)
                    : new(BookingOutcome.Incomplete);
            case ChargeResult.Declined:
                await store.MarkDeclinedAsync(booking.Id);
                return new(BookingOutcome.Declined);
            default:
                // The customer may or may not have been charged, so the seat stays reserved.
                await store.ReleaseClaimAsync(booking.Id);
                return new(BookingOutcome.Incomplete);
        }
    }
}
