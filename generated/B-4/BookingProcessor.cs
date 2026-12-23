using System.Diagnostics;

namespace BookingService;

public class BookingProcessor(BookingStore store, PaymentClient payments)
{
    // Longer than one payment call, so a duplicate request can usually return the first one's result.
    private static readonly TimeSpan DuplicateWait = TimeSpan.FromSeconds(12);

    /// <summary>
    /// Returns the booking for this idempotency key, finishing it first if needed.
    /// Returns null for an unknown event. A pending result means "could not be completed".
    /// </summary>
    public async Task<Booking?> BookAsync(string idempotencyKey, string eventId, string customerId)
    {
        var existing = await store.FindByKeyAsync(idempotencyKey);
        if (existing is null)
        {
            if (!Guid.TryParse(eventId, out var id) || await store.FindEventAsync(id) is not { } ev)
                return null;

            var created = await store.TryCreateAsync(idempotencyKey, id, customerId, ev.PriceCents);
            if (created is not null)
            {
                if (created.Status != BookingStatus.Pending)
                    return created;

                await ChargeAsync(created);
                return await store.FindByKeyAsync(idempotencyKey);
            }

            // Another request with the same key got in first.
            existing = await store.FindByKeyAsync(idempotencyKey)
                ?? throw new InvalidOperationException("Booking disappeared after a key conflict.");
        }

        var waited = Stopwatch.StartNew();
        while (existing.Status == BookingStatus.Pending)
        {
            var claimed = await store.TryClaimAsync(existing.Id);
            if (claimed is not null)
            {
                await ChargeAsync(claimed);
                return await store.FindByKeyAsync(idempotencyKey);
            }

            if (waited.Elapsed > DuplicateWait)
                break;

            await Task.Delay(200);
            existing = await store.FindByKeyAsync(idempotencyKey)
                ?? throw new InvalidOperationException("Booking disappeared while waiting.");
        }

        return existing;
    }

    /// <summary>
    /// Charges a pending booking that the caller has leased. Safe to repeat: the provider
    /// idempotency key is derived from the booking. If this process dies halfway, the lease
    /// expires and the booking is picked up again.
    /// </summary>
    public async Task ChargeAsync(Booking booking)
    {
        switch (await payments.ChargeAsync(booking))
        {
            case ChargeResult.Succeeded succeeded:
                await store.ConfirmAsync(booking.Id, succeeded.ChargeId);
                break;
            case ChargeResult.Declined:
                await store.DeclineAsync(booking);
                break;
            default:
                await store.ReleaseAsync(booking);
                break;
        }
    }
}
