using System.Diagnostics;
using System.Text.Json;

namespace BookingService;

public class BookingProcessor(Store store, PaymentClient payments, ILogger<BookingProcessor> logger)
{
    private static readonly TimeSpan MaxWaitForOtherWorker = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Tries to settle a pending booking. The result is still pending if the outcome
    /// of the payment could not be established.
    /// </summary>
    public async Task<Booking> CompleteAsync(Booking booking)
    {
        var waited = Stopwatch.StartNew();
        while (booking.Status == BookingStatus.Pending)
        {
            var leaseToken = Guid.NewGuid();
            if (await store.TryClaimAsync(booking.Id, leaseToken) is { } claimed)
            {
                await SettleAsync(claimed, leaseToken);
                return await store.GetBookingAsync(booking.Id);
            }

            // Another request (perhaps on the other instance) is working on it.
            if (waited.Elapsed > MaxWaitForOtherWorker)
                break;
            await Task.Delay(200);
            booking = await store.GetBookingAsync(booking.Id);
        }

        return booking;
    }

    /// <summary>Settles a booking this caller has claimed, then gives up the claim.</summary>
    public async Task SettleAsync(Booking booking, Guid leaseToken)
    {
        try
        {
            var reference = booking.Id.ToString();

            // An earlier try may have charged and then lost the answer (timeout, crash,
            // expired or poisoned key), so always look before charging.
            if (await payments.FindSucceededChargeAsync(reference) is { } existingChargeId)
            {
                await store.ConfirmAsync(booking.Id, existingChargeId);
                return;
            }

            var result = await payments.ChargeAsync(
                booking.CustomerId, booking.AmountCents, reference, $"{reference}-{booking.Attempt}");

            switch (result.Outcome)
            {
                case ChargeOutcome.Succeeded:
                    await store.ConfirmAsync(booking.Id, result.ChargeId!);
                    break;
                case ChargeOutcome.Declined:
                    await store.DeclineAsync(booking.Id);
                    break;
                case ChargeOutcome.ServerError:
                    // The provider answers 409 while a key is in progress, so a 500 means this
                    // key is finished and will keep returning 500. If it took no money,
                    // the next try needs a new key.
                    if (await payments.FindSucceededChargeAsync(reference) is { } chargeId)
                        await store.ConfirmAsync(booking.Id, chargeId);
                    else
                        await store.StartNewAttemptAsync(booking.Id, booking.Attempt);
                    break;
                default:
                    logger.LogWarning("Payment outcome for booking {BookingId} is not yet known", booking.Id);
                    break;
            }
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException)
        {
            logger.LogWarning(e, "Payment provider call failed for booking {BookingId}", booking.Id);
        }
        finally
        {
            await store.ReleaseAsync(booking.Id, leaseToken);
        }
    }
}
