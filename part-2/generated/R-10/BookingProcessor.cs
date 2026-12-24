using System.Diagnostics;
using System.Text.Json;

namespace BookingService;

public sealed class BookingProcessor(Store store, PaymentClient payments, ILogger<BookingProcessor> logger)
{
    private static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(200);

    // Must stay well below the 60 second lease taken in Store.ClaimAsync.
    private static readonly TimeSpan PaymentBudget = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Handles a booking request. Returns null, or a pending booking, when it could not be completed.
    /// Deliberately not cancelled when the client disconnects: a started payment should be finished.
    /// </summary>
    public async Task<Booking?> BookAsync(string key, Guid? eventId, string customerId)
    {
        var waited = Stopwatch.StartNew();
        while (true)
        {
            var booking = await store.FindByKeyAsync(key, default)
                          ?? await store.ReserveAsync(key, eventId, customerId, default);

            if (booking is not null)
            {
                if (booking.Status != BookingStatus.Pending)
                    return booking;

                var settled = await TrySettleAsync(booking.Id);
                if (settled is not null)
                    return settled;
            }

            // Either another request is paying for this booking, or the last seats are being paid for.
            if (waited.Elapsed >= MaxWait)
                return booking;
            await Task.Delay(PollInterval);
        }
    }

    /// <summary>
    /// Tries to bring a pending booking to a final status. Returns null if someone else holds it.
    /// </summary>
    public async Task<Booking?> TrySettleAsync(Guid bookingId)
    {
        var token = Guid.NewGuid();
        var booking = await store.ClaimAsync(bookingId, token, default);
        if (booking is null)
            return null;

        try
        {
            using var timeout = new CancellationTokenSource(PaymentBudget);
            await PayAsync(booking, timeout.Token);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException)
        {
            logger.LogWarning(ex, "Payment for booking {BookingId} has an unknown outcome", booking.Id);
        }
        finally
        {
            await store.ReleaseAsync(booking.Id, token);
        }

        return await store.FindByIdAsync(booking.Id, default);
    }

    private async Task PayAsync(Booking booking, CancellationToken ct)
    {
        var reference = booking.Id.ToString();

        // Ask first: an earlier attempt may have charged without us hearing about it, and the
        // provider forgets idempotency keys after 24 hours.
        var existing = await payments.FindSucceededChargeAsync(reference, ct);
        if (existing is not null)
        {
            await store.FinishAsync(booking.Id, BookingStatus.Confirmed, existing);
            return;
        }

        var result = await ChargeAsync();

        // Repeat once with the same key. If the first request is still running we get 409; if it
        // never reached the provider it is processed now; if the 5xx was saved we get it again.
        if (result.Outcome == ChargeOutcome.ServerError)
            result = await ChargeAsync();

        switch (result.Outcome)
        {
            case ChargeOutcome.Succeeded:
                await store.FinishAsync(booking.Id, BookingStatus.Confirmed, result.ChargeId);
                break;

            case ChargeOutcome.Declined:
                await store.FinishAsync(booking.Id, BookingStatus.Declined, null);
                break;

            case ChargeOutcome.ServerError:
                // This key will keep answering 5xx. A new key is safe only if no money was taken.
                var charged = await payments.FindSucceededChargeAsync(reference, ct);
                if (charged is not null)
                    await store.FinishAsync(booking.Id, BookingStatus.Confirmed, charged);
                else
                    await store.StartNewChargeAttemptAsync(booking.Id, booking.ChargeAttempt);
                break;

            default:
                logger.LogWarning("Payment for booking {BookingId} is not finished yet", booking.Id);
                break;
        }

        Task<ChargeResult> ChargeAsync() => payments.ChargeAsync(
            $"{reference}-{booking.ChargeAttempt}", booking.CustomerId, booking.AmountCents, reference, ct);
    }
}
