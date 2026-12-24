using System.Diagnostics;

namespace BookingService;

public class BookingProcessor(BookingStore store, PaymentClient payments, ILogger<BookingProcessor> logger)
{
    private static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(12);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(200);

    public async Task<IResult> BookAsync(string idempotencyKey, Guid? eventId, string customerId)
    {
        var waited = Stopwatch.StartNew();

        // Deliberately not cancelled when the client disconnects: a started payment is finished.
        while (true)
        {
            var booking = await store.FindByKeyAsync(idempotencyKey);
            var ownsLease = false;

            if (booking is null && await store.TryCreateAsync(idempotencyKey, eventId, customerId) is { } created)
            {
                booking = created.Booking;
                ownsLease = created.Created && booking.Status == BookingStatus.Pending;
            }

            if (booking is not null)
            {
                if (booking.Status != BookingStatus.Pending)
                {
                    return ToResult(booking);
                }

                if (ownsLease || await store.TryClaimAsync(booking.Id))
                {
                    return await SettleAsync(booking) is { } settled
                        ? ToResult(settled)
                        : Unavailable();
                }
            }

            // Either another request is paying for this key, or all free seats are held.
            if (waited.Elapsed >= MaxWait)
            {
                return Unavailable();
            }

            await Task.Delay(PollInterval);
        }
    }

    /// <summary>
    /// Charges a pending booking whose lease the caller holds, and records the outcome. Returns
    /// null if the outcome is unknown: the booking then stays pending and keeps its seat.
    /// </summary>
    public async Task<Booking?> SettleAsync(Booking booking)
    {
        ChargeResult result;
        try
        {
            // A free workshop has nothing to charge.
            result = booking.AmountCents == 0
                ? new ChargeResult(true, null)
                : await payments.ChargeAsync(booking);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Payment outcome unknown for booking {BookingId}", booking.Id);
            await store.ReleaseAsync(booking.Id);
            return null;
        }

        var status = result.Succeeded ? BookingStatus.Confirmed : BookingStatus.Declined;
        await store.CompleteAsync(booking.Id, status, result.ChargeId);
        return booking with { Status = status };
    }

    private static IResult ToResult(Booking booking) => booking.Status switch
    {
        BookingStatus.Confirmed => Results.Json(
            new
            {
                bookingId = booking.Id.ToString(),
                eventId = booking.EventId.ToString(),
                customerId = booking.CustomerId,
                status = BookingStatus.Confirmed,
            },
            statusCode: StatusCodes.Status201Created),
        BookingStatus.Declined => Error("payment_declined", StatusCodes.Status402PaymentRequired),
        BookingStatus.SoldOut => Error("sold_out", StatusCodes.Status409Conflict),
        BookingStatus.UnknownEvent => Error("not_found", StatusCodes.Status404NotFound),
        _ => Unavailable(),
    };

    private static IResult Unavailable() => Error("try_again", StatusCodes.Status503ServiceUnavailable);

    private static IResult Error(string error, int statusCode) =>
        Results.Json(new { error }, statusCode: statusCode);
}
