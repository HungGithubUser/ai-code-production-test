using System.Diagnostics;

namespace BookingService;

public class BookingProcessor(BookingStore store, IServiceScopeFactory scopes)
{
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(200);

    /// <summary>
    /// Returns the booking for this key. A status of pending means that it could not be
    /// completed now.
    /// </summary>
    public async Task<Booking> BookAsync(string idempotencyKey, string eventId, string customerId)
    {
        var booking = await store.FindByKeyAsync(idempotencyKey);
        if (booking is null)
        {
            await store.ReserveAsync(idempotencyKey, eventId, customerId);
            booking = await store.FindByKeyAsync(idempotencyKey)
                ?? throw new InvalidOperationException("Booking was not stored.");
        }

        // If another request (on either instance) is paying for this booking, wait for
        // its result: answering 5xx at once would use up the client's retries.
        var waited = Stopwatch.StartNew();
        while (booking.Status == BookingStatus.Pending && waited.Elapsed < WaitLimit)
        {
            if (await TryPayAsync(booking))
            {
                return await ReloadAsync(booking.Id);
            }

            await Task.Delay(PollInterval);
            booking = await ReloadAsync(booking.Id);
        }

        return booking;
    }

    /// <summary>Makes one payment attempt, unless someone else is already making one.</summary>
    public async Task<bool> TryPayAsync(Booking booking)
    {
        var owner = Guid.NewGuid();
        if (!await store.TryClaimAsync(booking.Id, owner))
        {
            return false;
        }

        var result = new PaymentResult(PaymentOutcome.Succeeded); // nothing to pay for a free event
        if (booking.PriceCents > 0)
        {
            await using var scope = scopes.CreateAsyncScope();
            result = await scope.ServiceProvider.GetRequiredService<PaymentClient>().ChargeAsync(booking);
        }

        switch (result.Outcome)
        {
            case PaymentOutcome.Succeeded:
                await store.ConfirmAsync(booking.Id, result.ChargeId);
                break;
            case PaymentOutcome.Declined:
                await store.DeclineAsync(booking.Id, owner);
                break;
            default:
                // Keep the seat: the customer may have paid. A later attempt finds out.
                await store.ReleaseClaimAsync(booking.Id, owner);
                break;
        }

        return true;
    }

    private async Task<Booking> ReloadAsync(string bookingId) =>
        await store.FindByIdAsync(bookingId) ?? throw new InvalidOperationException("Booking disappeared.");
}
