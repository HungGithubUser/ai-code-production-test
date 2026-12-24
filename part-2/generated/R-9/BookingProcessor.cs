namespace BookingService;

/// <summary>Takes the payment for a pending booking. Used by client requests and by the reconciler.</summary>
public class BookingProcessor(Store store, PaymentClient payments, ILogger<BookingProcessor> logger)
{
    /// <summary>The caller must hold the lease. The result is still pending if the outcome is unknown.</summary>
    public async Task<BookingRequest> SettleAsync(BookingRequest booking, Guid leaseToken)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            await ChargeAsync(booking, leaseToken, deadline.Token);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Booking {BookingId} could not be settled yet", booking.BookingId);
        }

        // Does nothing if the booking reached a final state.
        await store.ReleaseAsync(booking.KeyHash, leaseToken);
        return await store.FindAsync(booking.KeyHash) ?? booking;
    }

    private async Task ChargeAsync(BookingRequest booking, Guid leaseToken, CancellationToken ct)
    {
        var reference = $"booking:{booking.BookingId}";

        // After an earlier attempt, ask the provider what happened before charging. This also covers
        // idempotency keys that the provider has removed after 24 hours.
        if (booking.ChargeAttempted && await FindChargeAsync(reference, ct) is { } earlier)
        {
            await store.ConfirmAsync(booking.KeyHash, earlier);
            return;
        }

        if (!await store.MarkChargeAttemptedAsync(booking.KeyHash, leaseToken))
        {
            return;
        }

        var providerKey = $"{booking.BookingId}:{booking.ChargeGeneration}";
        Task<ChargeResult> Send() => payments.ChargeAsync(
            booking.CustomerId!, booking.AmountCents!.Value, reference, providerKey, ct);

        var result = await Send();
        if (result.Outcome == ChargeOutcome.InternalError)
        {
            // Ask again with the same key: a request that is still running would answer 409, not 500.
            result = await Send();
        }

        switch (result.Outcome)
        {
            case ChargeOutcome.Succeeded:
                // With more than one key in use, make sure only one charge remains.
                var keep = booking.ChargeGeneration > 0
                    ? await FindChargeAsync(reference, ct) ?? result.ChargeId!
                    : result.ChargeId!;
                await store.ConfirmAsync(booking.KeyHash, keep);
                break;

            case ChargeOutcome.Declined:
                if (booking.ChargeGeneration > 0 && await FindChargeAsync(reference, ct) is { } late)
                {
                    await store.ConfirmAsync(booking.KeyHash, late);
                }
                else
                {
                    await store.DeclineAsync(booking.KeyHash, leaseToken);
                }

                break;

            case ChargeOutcome.InternalError:
                // The provider repeats a saved 500 for this key, so it can never succeed.
                if (await FindChargeAsync(reference, ct) is { } charged)
                {
                    await store.ConfirmAsync(booking.KeyHash, charged);
                }
                else
                {
                    await store.NextChargeGenerationAsync(booking.KeyHash, leaseToken);
                }

                break;
        }
    }

    /// <summary>The successful charge for a booking, if any. Refunds any surplus ones.</summary>
    private async Task<string?> FindChargeAsync(string reference, CancellationToken ct)
    {
        var succeeded = (await payments.ListChargesAsync(reference, ct))
            .Where(charge => charge.Reference == reference && charge.Status == "succeeded")
            .ToList();

        foreach (var surplus in succeeded.Skip(1))
        {
            logger.LogError("Refunding surplus charge {ChargeId} for {Reference}", surplus.ChargeId, reference);
            await payments.RefundAsync(surplus.ChargeId, ct);
        }

        return succeeded.FirstOrDefault()?.ChargeId;
    }
}
