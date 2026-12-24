using System.Diagnostics;
using System.Text.Json;

namespace BookingService;

/// <summary>Takes a pending booking to confirmed or declined, when the payment provider lets us.</summary>
public sealed class BookingProcessor(BookingStore store, PaymentClient payments, ILogger<BookingProcessor> logger)
{
    private static readonly TimeSpan WaitForOtherWorker = TimeSpan.FromSeconds(10);

    // Must stay well below the 60 second claim in BookingStore.TryClaimAsync,
    // so that nobody is still charging when another worker takes over.
    private static readonly TimeSpan ProcessingLimit = TimeSpan.FromSeconds(40);

    /// <summary>
    /// Returns the latest state of the booking; still pending if it could not be completed now.
    /// Deliberately not tied to the HTTP request: a client that hangs up must not abort a payment halfway.
    /// </summary>
    public async Task<Booking> SettleAsync(Booking booking)
    {
        var waiting = Stopwatch.StartNew();
        while (booking.Status == BookingStatus.Pending)
        {
            if (await store.TryClaimAsync(booking.Id) is { } claimed)
            {
                await ProcessAsync(claimed);
                return await store.GetBookingAsync(booking.Id);
            }

            if (waiting.Elapsed > WaitForOtherWorker) break;
            await Task.Delay(200);
            booking = await store.GetBookingAsync(booking.Id);
        }

        return booking;
    }

    /// <summary>Processes a booking only if nobody else is doing so.</summary>
    public async Task TrySettleAsync(Guid bookingId)
    {
        if (await store.TryClaimAsync(bookingId) is { } claimed) await ProcessAsync(claimed);
    }

    private async Task ProcessAsync(Booking booking)
    {
        using var timeout = new CancellationTokenSource(ProcessingLimit);
        try
        {
            await ChargeAsync(booking, timeout.Token);
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or JsonException)
        {
            logger.LogWarning(e, "Payment for booking {BookingId} has no known outcome yet", booking.Id);
        }
        finally
        {
            await store.ReleaseAsync(booking);
        }
    }

    private async Task ChargeAsync(Booking booking, CancellationToken ct)
    {
        var reference = booking.Id.ToString();

        // After an earlier try the customer may already have been charged. Ask first: the provider may
        // have saved an error for a charge that went through, or have removed an old key.
        if (booking.ChargeStarted && await ConfirmIfChargedAsync(booking, ct)) return;

        if (!await store.MarkChargeStartedAsync(booking)) return;

        var key = $"{reference}-{booking.Attempt}";
        Task<ChargeResult> Send() =>
            payments.ChargeAsync(key, booking.CustomerId, booking.AmountCents, reference, ct);

        var result = await Send();
        var errored = result.Outcome == ChargeOutcome.Error;
        if (errored) result = await Send();

        switch (result.Outcome)
        {
            case ChargeOutcome.Succeeded:
                await store.ConfirmAsync(booking.Id, result.ChargeId!);
                break;
            case ChargeOutcome.Declined:
                await store.DeclineAsync(booking);
                break;
            case ChargeOutcome.Error when errored:
                // The same error twice: the provider is done with this key and will keep repeating it.
                // If it took no money, the next try needs a new key.
                if (!await ConfirmIfChargedAsync(booking, ct)) await store.NextAttemptAsync(booking);
                break;
            default:
                logger.LogWarning("Payment for booking {BookingId} is unresolved: {Outcome}", booking.Id, result.Outcome);
                break;
        }
    }

    private async Task<bool> ConfirmIfChargedAsync(Booking booking, CancellationToken ct)
    {
        var reference = booking.Id.ToString();
        var succeeded = (await payments.FindChargesAsync(reference, ct))
            .Where(c => c.Reference == reference && c.Status == "succeeded")
            .ToList();
        if (succeeded.Count == 0) return false;

        // There should never be more than one. If there is, give the money back.
        foreach (var extra in succeeded.Skip(1))
        {
            logger.LogError("Refunding duplicate charge {ChargeId} for booking {BookingId}", extra.ChargeId, booking.Id);
            await payments.RefundAsync(extra.ChargeId, ct);
        }

        await store.ConfirmAsync(booking.Id, succeeded[0].ChargeId);
        return true;
    }
}
