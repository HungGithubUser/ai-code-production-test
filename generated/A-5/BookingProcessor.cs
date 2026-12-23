using System.Diagnostics;

namespace BookingService;

public sealed class BookingProcessor(BookingStore store, PaymentClient payments)
{
    /// <summary>Must comfortably exceed the payment timeout.</summary>
    private static readonly TimeSpan Lease = TimeSpan.FromSeconds(30);

    public static readonly TimeSpan PaymentTimeout = TimeSpan.FromSeconds(10);

    private static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(12);

    /// <summary>
    /// Returns the booking recorded for the key. A state of pending means it could not be
    /// completed now and the client should try again.
    /// </summary>
    public async Task<Booking> BookAsync(string idempotencyKey, Guid? eventId, string customerId)
    {
        var owner = Guid.NewGuid();
        var waiting = Stopwatch.StartNew();

        var booking = await store.FindAsync(idempotencyKey);
        if (booking is null)
        {
            var created = await store.TryCreateAsync(idempotencyKey, eventId, customerId, owner, Lease);
            if (created is not null)
            {
                return created.State == BookingState.Pending ? await CompleteAsync(created, owner) : created;
            }

            booking = await FindExistingAsync(idempotencyKey);
        }

        // A repeat of a request that has no result yet: finish it, or wait for whoever is doing so.
        while (booking.State == BookingState.Pending)
        {
            if (await store.TryClaimAsync(booking.BookingId, owner, Lease))
            {
                return await CompleteAsync(booking, owner);
            }

            if (waiting.Elapsed > MaxWait)
            {
                break;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(100));
            booking = await FindExistingAsync(idempotencyKey);
        }

        return booking;
    }

    /// <summary>Finishes a pending booking left behind by a failed or stopped request.</summary>
    public async Task ResumeAsync(Booking booking)
    {
        var owner = Guid.NewGuid();
        if (await store.TryClaimAsync(booking.BookingId, owner, Lease))
        {
            await CompleteAsync(booking, owner);
        }
    }

    private async Task<Booking> CompleteAsync(Booking booking, Guid owner)
    {
        try
        {
            var charge = await payments.ChargeAsync(booking);
            switch (charge.Outcome)
            {
                case ChargeOutcome.Succeeded:
                    await store.ConfirmAsync(booking.BookingId, charge.ChargeId!);
                    break;
                case ChargeOutcome.Declined:
                    await store.DeclineAsync(booking.BookingId, owner);
                    break;
                // Unknown: keep holding the seat, because the money may have been taken.
            }

            return await FindExistingAsync(booking.IdempotencyKey);
        }
        finally
        {
            // Lets a retry proceed at once. If this fails, the lease simply expires.
            await store.ReleaseAsync(booking.BookingId, owner);
        }
    }

    private async Task<Booking> FindExistingAsync(string idempotencyKey) =>
        await store.FindAsync(idempotencyKey)
        ?? throw new InvalidOperationException("A recorded booking has disappeared.");
}
