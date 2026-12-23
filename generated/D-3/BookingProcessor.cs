using System.Diagnostics;

namespace BookingService;

public class BookingProcessor(BookingStore store, PaymentClient payments)
{
    private static readonly TimeSpan DuplicateWait = TimeSpan.FromSeconds(25);

    // Deliberately takes no request cancellation token: once a charge may be under way,
    // a client that disconnects must not stop us from recording the result.
    public async Task<IResult> BookAsync(Guid eventId, string customerId, string key)
    {
        var waiting = Stopwatch.StartNew();
        var reservation = await store.ReserveAsync(eventId, customerId, key);

        // Another request with the same key is paying right now: wait for its result.
        while (reservation.State == ReservationState.InProgress && waiting.Elapsed < DuplicateWait)
        {
            await Task.Delay(250);
            reservation = await store.ReserveAsync(eventId, customerId, key);
        }

        return reservation.State switch
        {
            ReservationState.EventNotFound => Results.NotFound(),
            ReservationState.SoldOut => Results.Conflict(new ErrorResponse("sold_out")),
            ReservationState.Declined => Declined(),
            ReservationState.Confirmed => Confirmed(reservation.BookingId, eventId, customerId),
            ReservationState.Claimed => await PayAsync(reservation, eventId, customerId),
            _ => Incomplete(),
        };
    }

    private async Task<IResult> PayAsync(Reservation reservation, Guid eventId, string customerId)
    {
        var id = reservation.BookingId;

        // Free events need no payment.
        var charge = new ChargeResult(ChargeOutcome.Succeeded);
        if (reservation.AmountCents > 0)
        {
            charge = await payments.ChargeAsync(id, customerId, reservation.AmountCents);
            if (charge.Outcome == ChargeOutcome.Unknown)
            {
                charge = await payments.ChargeAsync(id, customerId, reservation.AmountCents);
            }
        }

        switch (charge.Outcome)
        {
            case ChargeOutcome.Succeeded:
                // If the seat was given up meanwhile, the reconciler refunds the charge.
                return await store.ConfirmAsync(id, charge.ChargeId)
                    ? Confirmed(id, eventId, customerId)
                    : Incomplete();

            case ChargeOutcome.Declined:
                await store.DeclineAsync(id);
                return Declined();

            default:
                // Keep the seat until the reconciler or a retry finds out what happened.
                await store.UnlockAsync(id);
                return Incomplete();
        }
    }

    private static IResult Confirmed(Guid bookingId, Guid eventId, string customerId) => Results.Json(
        new BookingResponse(bookingId.ToString(), eventId.ToString(), customerId, "confirmed"),
        statusCode: StatusCodes.Status201Created);

    private static IResult Declined() => Results.Json(
        new ErrorResponse("payment_declined"), statusCode: StatusCodes.Status402PaymentRequired);

    private static IResult Incomplete() => Results.Json(
        new ErrorResponse("booking_incomplete"), statusCode: StatusCodes.Status503ServiceUnavailable);
}
