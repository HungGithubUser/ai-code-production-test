using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace BookingService;

public sealed class BookingProcessor(Store store, PaymentClient payments)
{
    // How long a duplicate request waits for the attempt that is already running.
    private static readonly TimeSpan DuplicateWait = TimeSpan.FromSeconds(12);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(200);

    public async Task<IResult> BookAsync(string eventId, string customerId, string idempotencyKey)
    {
        var keyHash = SHA256.HashData(Encoding.UTF8.GetBytes(idempotencyKey));

        // The key is looked up first: a used key returns its first result, whatever else was sent.
        var booking = await store.FindByKeyAsync(keyHash);
        if (booking is null)
        {
            if (!Guid.TryParse(eventId, out var id))
            {
                return Results.NotFound();
            }

            var (outcome, created) = await store.CreateBookingAsync(keyHash, idempotencyKey, id, customerId);
            if (outcome == CreateOutcome.EventNotFound)
            {
                return Results.NotFound();
            }

            if (outcome == CreateOutcome.Created)
            {
                // This request already holds the lease on a new pending booking.
                return ToResult(created!.Status == BookingStatus.Pending
                    ? await ChargeAsync(created)
                    : created);
            }

            booking = await store.FindByKeyAsync(keyHash)
                ?? throw new InvalidOperationException("A used idempotency key has no booking.");
        }

        var waited = Stopwatch.StartNew();
        while (booking.Status == BookingStatus.Pending)
        {
            if (await store.TryClaimAsync(booking.Id) is { } claimed)
            {
                return ToResult(await ChargeAsync(claimed));
            }

            if (waited.Elapsed >= DuplicateWait)
            {
                break;
            }

            await Task.Delay(PollInterval);
            booking = await store.GetBookingAsync(booking.Id);
        }

        return ToResult(booking);
    }

    /// <summary>
    /// Charges a leased pending booking and saves the result. Safe to repeat: the
    /// provider returns the original charge for a key it has already seen.
    /// </summary>
    public async Task<Booking> ChargeAsync(Booking booking)
    {
        switch (await payments.ChargeAsync(booking))
        {
            case ChargeResult.Succeeded succeeded:
                await store.ConfirmAsync(booking.Id, succeeded.ChargeId);
                break;
            case ChargeResult.Declined:
                await store.DeclineAsync(booking.Id);
                break;
            default:
                // The seat stays held until a later attempt learns the outcome.
                await store.ReleaseAsync(booking.Id, booking.LeaseToken);
                break;
        }

        return await store.GetBookingAsync(booking.Id);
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
        BookingStatus.SoldOut => Error("sold_out", StatusCodes.Status409Conflict),
        BookingStatus.Declined => Error("payment_declined", StatusCodes.Status402PaymentRequired),
        _ => Error("booking_pending", StatusCodes.Status503ServiceUnavailable),
    };

    private static IResult Error(string error, int statusCode) =>
        Results.Json(new { error }, statusCode: statusCode);
}
