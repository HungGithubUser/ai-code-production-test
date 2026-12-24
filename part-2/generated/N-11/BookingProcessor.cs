using System.Diagnostics;

namespace BookingService;

/// <summary>
/// The booking flow. A seat is held before any money is taken, so a successful charge always has a
/// seat. A booking stays pending until the provider gives a definite answer.
/// </summary>
public sealed class BookingProcessor(BookingStore store, PaymentClient payments)
{
    private static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Returns the booking for this key, still pending if it could not be completed,
    /// or null if the event is unknown.
    /// </summary>
    public async Task<Booking?> BookAsync(Guid eventId, string idempotencyKey, string customerId, CancellationToken aborted)
    {
        var existing = await store.FindByKeyAsync(idempotencyKey);
        if (existing is not null)
            return await ResumeAsync(existing, aborted);

        var reservation = await store.ReserveAsync(eventId, idempotencyKey, customerId);
        if (reservation is null)
            return null;

        var (booking, token) = reservation.Value;
        return token is { } owned
            ? await PayAsync(booking, owned)
            : await ResumeAsync(booking, aborted);
    }

    /// <summary>
    /// Finishes a booking that an earlier request left pending. While another request is working on
    /// it, waits for that one's result.
    /// </summary>
    private async Task<Booking> ResumeAsync(Booking booking, CancellationToken aborted)
    {
        var waited = Stopwatch.StartNew();
        while (booking.Status == BookingStatus.Pending)
        {
            if (await store.TryClaimAsync(booking.Id) is { } claim)
                return await PayAsync(claim.Booking, claim.Token);

            if (waited.Elapsed > MaxWait)
                break;

            await Task.Delay(TimeSpan.FromMilliseconds(200), aborted);
            booking = (await store.FindByIdAsync(booking.Id))!;
        }

        return booking;
    }

    /// <summary>
    /// Charges a booking the caller has claimed. Deliberately not cancelled when the client goes
    /// away: once a charge is sent, its result should be recorded.
    /// </summary>
    public async Task<Booking> PayAsync(Booking booking, Guid token)
    {
        var result = booking.AmountCents == 0
            ? new ChargeResult(ChargeOutcome.Succeeded)
            : await payments.ChargeAsync(booking);

        switch (result.Outcome)
        {
            case ChargeOutcome.Succeeded:
                await store.ConfirmAsync(booking.Id, result.ChargeId);
                break;
            case ChargeOutcome.Declined:
                await store.DeclineAsync(booking.Id, token);
                break;
            default:
                await store.ReleaseAsync(booking.Id, token);
                break;
        }

        return (await store.FindByIdAsync(booking.Id))!;
    }
}
