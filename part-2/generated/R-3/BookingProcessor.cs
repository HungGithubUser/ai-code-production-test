using System.Net;
using System.Text.Json;

namespace BookingService;

/// <summary>
/// Moves a pending booking towards confirmed or declined. Safe to run again after any failure,
/// including a crash: used both by client requests and by <see cref="RecoveryWorker"/>.
/// </summary>
public class BookingProcessor(BookingStore store, PaymentClient payments, ILogger<BookingProcessor> logger)
{
    public async Task ProcessAsync(Guid bookingId)
    {
        var claim = await store.ClaimAsync(bookingId);
        if (claim is null)
            return;

        // Kept below the 90 second lease.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try
        {
            await SettleAsync(claim, timeout.Token);
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or JsonException)
        {
            // The outcome is unknown, so the booking stays pending and keeps its seat.
            logger.LogWarning(e, "Payment for booking {BookingId} is unresolved", bookingId);
        }
        finally
        {
            await store.ReleaseAsync(claim);
        }
    }

    private async Task SettleAsync(Claim claim, CancellationToken cancellationToken)
    {
        var reference = $"booking-{claim.BookingId:N}";

        // Anything sent earlier may have charged the customer, so ask before sending again.
        if (claim.ChargeSent || claim.Attempt > 1)
        {
            if (await TryConfirmExistingChargeAsync(claim, reference, cancellationToken))
                return;

            if (claim.KeyTooOld)
            {
                // Reusing the key could charge again. Nothing was charged, so free the seat.
                await store.ExpireAsync(claim);
                return;
            }
        }

        // Recorded before sending, so that a crash cannot hide that a charge may exist.
        await store.MarkChargeSentAsync(claim);

        var idempotencyKey = $"{reference}-{claim.Attempt}";
        Task<ChargeResult> Send() => payments.ChargeAsync(
            claim.CustomerId, claim.AmountCents, reference, idempotencyKey, cancellationToken);

        var result = await Send();

        // A 500 may be saved under the key or not. Asking once more tells a passing error
        // (different answer) from a saved one (500 again).
        if (result.Status == HttpStatusCode.InternalServerError)
            result = await Send();

        switch (result.Status)
        {
            case HttpStatusCode.Created:
                await store.ConfirmAsync(claim, result.ChargeId!);
                break;

            case HttpStatusCode.PaymentRequired:
                await store.DeclineAsync(claim);
                break;

            case HttpStatusCode.InternalServerError:
                // This key will only ever answer 500. If it took no money, use a new key next time.
                if (!await TryConfirmExistingChargeAsync(claim, reference, cancellationToken))
                    await store.NextAttemptAsync(claim);
                break;

            default:
                logger.LogWarning("Charge for booking {BookingId} answered {Status}; will retry",
                    claim.BookingId, (int)result.Status);
                break;
        }
    }

    private async Task<bool> TryConfirmExistingChargeAsync(
        Claim claim, string reference, CancellationToken cancellationToken)
    {
        var charges = await payments.FindSucceededAsync(reference, cancellationToken);
        if (charges.Count == 0)
            return false;

        // Safety net: should there ever be more than one charge, keep one and return the rest.
        foreach (var extra in charges.Skip(1))
        {
            logger.LogError("Refunding duplicate charge {ChargeId} of booking {BookingId}",
                extra.ChargeId, claim.BookingId);
            await payments.RefundAsync(extra.ChargeId, cancellationToken);
        }

        await store.ConfirmAsync(claim, charges[0].ChargeId);
        return true;
    }
}
