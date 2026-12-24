namespace BookingService;

public sealed class BookingProcessor(BookingStore store, PaymentClient payments, ILogger<BookingProcessor> logger)
{
    private static readonly TimeSpan DuplicateWait = TimeSpan.FromSeconds(12);
    private static readonly TimeSpan RecoveryDelay = TimeSpan.FromSeconds(10);

    /// <summary>Returns the booking for this key. A pending status means it could not be completed yet.</summary>
    public async Task<Booking> BookAsync(string key, Guid? eventId, string customerId, CancellationToken aborted)
    {
        var created = await store.TryCreateAsync(key, eventId, customerId);
        if (created is not null)
        {
            return created.Status == BookingStatus.Pending ? await SettleAsync(created) : created;
        }

        // The key was used before: return its result, or finish it if nobody else is doing so.
        var deadline = DateTime.UtcNow + DuplicateWait;
        while (true)
        {
            var existing = await store.FindByKeyAsync(key)
                ?? throw new InvalidOperationException("Booking for a used key is missing.");
            if (existing.Status != BookingStatus.Pending)
            {
                return existing;
            }

            var claimed = await store.TryClaimAsync(key);
            if (claimed is not null)
            {
                return await SettleAsync(claimed);
            }

            if (DateTime.UtcNow >= deadline)
            {
                return existing;
            }

            await Task.Delay(100, aborted);
        }
    }

    /// <summary>
    /// Takes a leased pending booking to its result. Deliberately not cancelled when the client
    /// disconnects: a started payment should be recorded.
    /// </summary>
    public async Task<Booking> SettleAsync(Booking booking)
    {
        var token = booking.LockToken!.Value;
        var charge = await payments.ChargeAsync(booking.Id, booking.CustomerId, booking.AmountCents);

        switch (charge.Outcome)
        {
            case ChargeOutcome.Succeeded:
                if (await store.ConfirmAsync(booking.Id, charge.ChargeId!))
                {
                    return booking with { Status = BookingStatus.Confirmed };
                }

                break;

            case ChargeOutcome.Declined:
                await store.DeclineAsync(booking.Id, token);
                break;

            default:
                await store.ReleaseAsync(booking.Id, token, RecoveryDelay);
                return booking;
        }

        // Read what was actually stored, in case another worker got there first.
        var current = await store.FindByIdAsync(booking.Id)
            ?? throw new InvalidOperationException($"Booking {booking.Id} is missing.");

        if (charge.Outcome == ChargeOutcome.Succeeded && current.Status != BookingStatus.Confirmed)
        {
            // Should not happen with a provider that honours idempotency keys. No booking, so no charge.
            logger.LogError("Refunding charge {ChargeId}: booking {BookingId} is {Status}",
                charge.ChargeId, booking.Id, current.Status);
            await payments.RefundAsync(charge.ChargeId!);
        }

        return current;
    }
}
