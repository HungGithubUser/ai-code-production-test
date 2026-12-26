using System.Diagnostics;

namespace BookingService;

public enum BookResultKind { Completed, UnknownEvent, NotCompleted }

public sealed record BookResult(BookResultKind Kind, Booking? Booking = null);

/// <summary>
/// Books in three steps: take a seat (committed), charge, record the outcome. The booking row is written
/// before the provider is called, so whatever goes wrong in between can be found and finished later.
/// </summary>
public sealed class BookingProcessor(BookingStore store, PaymentProvider payments, ILogger<BookingProcessor> logger)
{
    private static readonly TimeSpan MaxWaitForOtherRequest = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan MaxChargeRetryTime = TimeSpan.FromSeconds(15);

    public async Task<BookResult> BookAsync(Guid eventId, string customerId, string idempotencyKey)
    {
        var lease = Guid.NewGuid();
        var claimed = await store.TryStartAsync(eventId, customerId, idempotencyKey, lease);
        var waiting = Stopwatch.StartNew();

        while (claimed is null)
        {
            // The key was used before (or the event is unknown): return that result, or continue that work.
            var existing = await store.FindByKeyAsync(idempotencyKey);
            if (existing is null)
                return new BookResult(BookResultKind.UnknownEvent);
            if (IsFinal(existing))
                return new BookResult(BookResultKind.Completed, existing);

            claimed = existing.Status == BookingStatus.Released
                ? await store.TryRestartAsync(existing.Id, lease)
                : await store.TryClaimAsync(existing.Id, lease);

            if (claimed is null)
            {
                if (waiting.Elapsed > MaxWaitForOtherRequest)
                    return new BookResult(BookResultKind.NotCompleted);
                await Task.Delay(200);
            }
        }

        if (claimed.Status == BookingStatus.Pending)
        {
            await SettleAsync(claimed, lease);
            claimed = await store.FindByKeyAsync(idempotencyKey);
        }

        return claimed is not null && IsFinal(claimed)
            ? new BookResult(BookResultKind.Completed, claimed)
            : new BookResult(BookResultKind.NotCompleted);
    }

    /// <summary>
    /// Brings a pending booking, leased by the caller, to an outcome. When the provider gives no certainty
    /// the booking stays pending, with its seat, and is settled later.
    /// </summary>
    public async Task SettleAsync(Booking booking, Guid lease)
    {
        // Same reference for all attempts, so one lookup finds every charge for this booking.
        var reference = booking.Id.ToString();

        if (booking.ChargeSent || booking.Attempt > 1)
        {
            // Lookup first: the provider may have forgotten an old key, or have charged in an earlier attempt.
            var charges = await payments.FindChargesAsync(reference);
            if (charges is null)
            {
                await store.PauseAsync(booking.Id, lease);
                return;
            }
            if (charges.Count > 0)
            {
                await store.ConfirmAsync(booking.Id, lease, charges[0]);
                return;
            }
        }

        if (booking.AttemptExpired)
        {
            // Too late to charge a customer who may have left, and far from the provider's 24-hour key limit.
            if (booking.ChargeQuiet)
                await store.ReleaseAsync(booking.Id, lease);
            else
                await store.PauseAsync(booking.Id, lease);
            return;
        }

        var providerKey = $"{booking.Id}-{booking.Attempt}";
        var elapsed = Stopwatch.StartNew();
        var errorsInARow = 0;

        do
        {
            if (!await store.MarkSendingAsync(booking.Id, lease))
                return; // Someone else has taken over.

            var answer = await payments.ChargeAsync(booking.CustomerId, booking.AmountCents, reference, providerKey);
            switch (answer.Outcome)
            {
                case ChargeOutcome.Succeeded:
                    await store.ConfirmAsync(booking.Id, lease, answer.ChargeId!);
                    return;

                case ChargeOutcome.Declined:
                    await store.DeclineAsync(booking.Id, lease);
                    return;

                case ChargeOutcome.Error:
                    // A repeated error means the request is no longer in progress (that would be a 409) and the
                    // key is of no more use. The error does not tell whether money was taken; the lookup does.
                    if (++errorsInARow == 2)
                    {
                        await SettleAfterErrorAsync(booking, lease, reference);
                        return;
                    }
                    break;

                default:
                    errorsInARow = 0;
                    break;
            }

            await Task.Delay(300);
        } while (elapsed.Elapsed < MaxChargeRetryTime);

        logger.LogWarning("Payment outcome of booking {BookingId} is unknown; it will be settled later", booking.Id);
        await store.PauseAsync(booking.Id, lease);
    }

    private async Task SettleAfterErrorAsync(Booking booking, Guid lease, string reference)
    {
        var charges = await payments.FindChargesAsync(reference);
        if (charges is null)
        {
            await store.PauseAsync(booking.Id, lease);
        }
        else if (charges.Count > 0)
        {
            await store.ConfirmAsync(booking.Id, lease, charges[0]);
        }
        else
        {
            logger.LogWarning("Payment attempt {Attempt} of booking {BookingId} failed without a charge",
                booking.Attempt, booking.Id);
            await store.ReleaseAsync(booking.Id, lease);
        }
    }

    /// <summary>
    /// Refunds every charge that does not belong to a confirmed booking. Needed when a charge of a failed
    /// attempt becomes visible only after that attempt was given up.
    /// </summary>
    public async Task AuditAsync(Booking booking, Guid lease)
    {
        var charges = await payments.FindChargesAsync(booking.Id.ToString());
        var completed = charges is not null;

        foreach (var chargeId in charges ?? [])
        {
            if (chargeId == booking.ChargeId)
                continue;
            if (!await store.RenewLeaseAsync(booking.Id, lease))
                return;

            var refunded = await payments.RefundAsync(chargeId);
            completed &= refunded;
            logger.LogWarning("Stray charge {ChargeId} of booking {BookingId}: refunded = {Refunded}",
                chargeId, booking.Id, refunded);
        }

        await store.EndAuditAsync(booking.Id, lease, completed);
    }

    private static bool IsFinal(Booking booking) =>
        booking.Status is BookingStatus.Confirmed or BookingStatus.Declined or BookingStatus.SoldOut;
}
