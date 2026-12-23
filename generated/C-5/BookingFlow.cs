using System.Diagnostics;

namespace BookingService;

public sealed class BookingFlow(Database db, PaymentClient payments)
{
    // Longer than all charge attempts together. Only matters if an instance dies while charging.
    private static readonly TimeSpan Lease = TimeSpan.FromSeconds(60);

    // How long a repeated request waits for the one that is already charging.
    private static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(200);

    /// <summary>
    /// Returns the booking belonging to the key, or null if the event is unknown.
    /// A returned status of "pending" means the booking could not be completed for now.
    /// </summary>
    public async Task<Booking?> BookAsync(Guid? eventId, string customerId, string key)
    {
        var existing = await db.FindBookingByKeyAsync(key);
        if (existing is not null)
        {
            return await ResolveAsync(existing);
        }

        if (eventId is null)
        {
            return null;
        }

        var id = Guid.NewGuid();
        var token = Guid.NewGuid();
        if (!await db.TryReserveAsync(id, eventId.Value, customerId, key, token, Lease))
        {
            return null;
        }

        var booking = await db.FindBookingByKeyAsync(key)
            ?? throw new InvalidOperationException("Booking disappeared after reservation.");

        // A different id means a simultaneous request with the same key got there first.
        return booking.Id == id && booking.Status == BookingStatus.Pending
            ? await ChargeAsync(booking, token)
            : await ResolveAsync(booking);
    }

    /// <summary>Finishes a pending booking that no request has worked on for a while.</summary>
    public async Task SettleAbandonedAsync(Guid id, TimeSpan idle)
    {
        var token = Guid.NewGuid();
        if (await db.TryClaimAsync(id, token, Lease, idle)
            && await db.FindBookingAsync(id) is { } booking)
        {
            await ChargeAsync(booking, token);
        }
    }

    private async Task<Booking> ResolveAsync(Booking booking)
    {
        var waited = Stopwatch.StartNew();
        while (booking.Status == BookingStatus.Pending && waited.Elapsed < MaxWait)
        {
            var token = Guid.NewGuid();
            if (await db.TryClaimAsync(booking.Id, token, Lease, TimeSpan.Zero))
            {
                return await ChargeAsync(booking, token);
            }

            await Task.Delay(PollInterval);
            booking = await db.FindBookingAsync(booking.Id) ?? booking;
        }

        return booking;
    }

    private async Task<Booking> ChargeAsync(Booking booking, Guid leaseToken)
    {
        try
        {
            var outcome = await payments.ChargeAsync(booking);
            if (outcome.Result == ChargeResult.Succeeded)
            {
                await db.CompleteAsync(booking.Id, BookingStatus.Confirmed, outcome.ChargeId);
            }
            else if (outcome.Result == ChargeResult.Declined)
            {
                await db.CompleteAsync(booking.Id, BookingStatus.Declined, null);
            }

            return await db.FindBookingAsync(booking.Id) ?? booking;
        }
        finally
        {
            // No effect once the booking is completed. Otherwise a retry can take over at once.
            await db.ReleaseAsync(booking.Id, leaseToken);
        }
    }
}
