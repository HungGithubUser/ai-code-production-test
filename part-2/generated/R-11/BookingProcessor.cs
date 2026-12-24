using System.Text.Json;

namespace BookingService;

/// <summary>
/// Takes a pending booking towards confirmed or declined. Safe to run again after any failure or crash:
///  - the provider is asked for an existing charge before a new one is requested, which also covers
///    idempotency keys that the provider has removed after 24 hours;
///  - the provider key is derived from the booking, so a repeated request does not charge again;
///  - whenever the result is not known, the booking stays pending and keeps its seat.
/// </summary>
public sealed class BookingProcessor(Store store, PaymentClient payments, ILogger<BookingProcessor> logger)
{
    /// <summary>The caller must hold the lease identified by <paramref name="token"/>; it is released here.</summary>
    public async Task ProcessAsync(Guid bookingId, Guid token)
    {
        try
        {
            var booking = await store.FindByIdAsync(bookingId);
            if (booking is { Status: BookingStatus.Pending })
                await PayAsync(booking, token);
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or JsonException)
        {
            logger.LogWarning(e, "Payment provider call failed for booking {BookingId}; will retry", bookingId);
        }
        finally
        {
            await store.ReleaseAsync(bookingId, token);
        }
    }

    private async Task PayAsync(Booking booking, Guid token)
    {
        var reference = $"booking:{booking.Id}";

        if (await SettleExistingAsync(booking.Id, reference))
            return;

        var key = $"{booking.Id}-{booking.ChargeAttempt}";
        Task<ChargeResult> SendCharge() => payments.ChargeAsync(key, booking.CustomerId, booking.AmountCents, reference);

        var result = await SendCharge();

        // Ask once more with the same key: this is harmless, and shows whether the error is a saved one.
        var firstWasServerError = result.Outcome == ChargeOutcome.ServerError;
        if (firstWasServerError)
            result = await SendCharge();

        switch (result.Outcome)
        {
            case ChargeOutcome.Succeeded:
                // After a new attempt an older one could have charged too, so look before confirming.
                if (booking.ChargeAttempt > 1 && await SettleExistingAsync(booking.Id, reference))
                    return;
                await store.ConfirmAsync(booking.Id, result.ChargeId!);
                break;

            case ChargeOutcome.Declined:
                if (booking.ChargeAttempt > 1 && await SettleExistingAsync(booking.Id, reference))
                    return;
                await store.DeclineAsync(booking.Id, token);
                break;

            case ChargeOutcome.ServerError when firstWasServerError:
                // The provider repeats this answer for this key for as long as it keeps the key.
                // A new key is only safe if the failed request did not take money.
                if (await SettleExistingAsync(booking.Id, reference))
                    return;
                logger.LogWarning("Saved provider error for booking {BookingId}; next retry uses a new key", booking.Id);
                await store.NextChargeAttemptAsync(booking.Id, token, booking.ChargeAttempt);
                break;

            default:
                logger.LogWarning("Payment result unknown for booking {BookingId}; will retry", booking.Id);
                break;
        }
    }

    /// <summary>Confirms the booking if the customer has already paid, refunding any surplus charges first.</summary>
    private async Task<bool> SettleExistingAsync(Guid bookingId, string reference)
    {
        var charges = await payments.FindSucceededAsync(reference);
        if (charges.Count == 0)
            return false;

        foreach (var surplus in charges.Skip(1))
        {
            logger.LogWarning("Refunding surplus charge {ChargeId} of booking {BookingId}", surplus.ChargeId, bookingId);
            await payments.RefundAsync(surplus.ChargeId);
        }

        await store.ConfirmAsync(bookingId, charges[0].ChargeId);
        return true;
    }
}
