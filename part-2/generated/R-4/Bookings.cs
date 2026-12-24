using System.Diagnostics;
using System.Text.Json;

namespace BookingService;

public sealed class Bookings(Store store, PaymentProvider payments, ILogger<Bookings> logger)
{
    private static readonly TimeSpan SeatWait = TimeSpan.FromSeconds(5);

    public async Task<IResult> BookAsync(string eventId, string key, string customerId)
    {
        // If the last seats are held by payments in progress, the answer is not known yet:
        // those payments may still be declined. Wait a little rather than store "sold_out".
        var waited = Stopwatch.StartNew();
        Booking? booking;
        while ((booking = await store.FindOrReserveAsync(eventId, key, customerId)) is null)
        {
            if (waited.Elapsed > SeatWait)
                return Error(503, "try_again");
            await Task.Delay(200);
        }

        if (booking.Status == BookingStatus.Pending)
            booking = await SettleAsync(booking.Id);

        return booking.Status switch
        {
            BookingStatus.Confirmed => Results.Json(new
            {
                bookingId = booking.Id,
                eventId = booking.EventId,
                customerId = booking.CustomerId,
                status = BookingStatus.Confirmed,
            }, statusCode: 201),
            BookingStatus.SoldOut => Error(409, "sold_out"),
            BookingStatus.Declined => Error(402, "payment_declined"),
            BookingStatus.EventNotFound => Error(404, "event_not_found"),
            _ => Error(502, "payment_unconfirmed"),
        };
    }

    /// <summary>
    /// Tries to bring a pending booking to a final state. Safe to run concurrently and to repeat.
    /// A booking stays pending (and keeps its seat) as long as money may have been taken or may still be.
    /// </summary>
    public async Task<Booking> SettleAsync(string bookingId)
    {
        var booking = await store.TouchAsync(bookingId);
        if (booking.Status != BookingStatus.Pending)
            return booking;

        try
        {
            await PayAsync(booking);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException)
        {
            logger.LogWarning(e, "Payment provider call failed for booking {BookingId}", booking.Id);
        }

        return await store.TouchAsync(bookingId);
    }

    private async Task PayAsync(Booking booking)
    {
        var reference = $"booking-{booking.Id}";

        // Always look first: an earlier try may have charged without us hearing of it,
        // and the provider may since have forgotten the idempotency key.
        var charges = await payments.FindSucceededAsync(reference);
        if (charges.Count == 0)
        {
            var result = await payments.ChargeAsync(
                booking.CustomerId, booking.AmountCents, reference, $"{reference}-{booking.ChargeAttempt}");

            switch (result.Outcome)
            {
                case ChargeOutcome.Succeeded:
                    charges = [result.ChargeId!];
                    break;
                case ChargeOutcome.Declined:
                    await store.DeclineAsync(booking.Id);
                    return;
                case ChargeOutcome.ServerError:
                    charges = await payments.FindSucceededAsync(reference);
                    if (charges.Count > 0) break;
                    // No money was taken and this key would only repeat the error.
                    await store.NextChargeAttemptAsync(booking.Id, booking.ChargeAttempt);
                    return;
                default:
                    return;
            }
        }

        var kept = await store.ClaimChargeAsync(booking.Id, charges[0]);

        // More than one charge is only possible after a retry with a new key or a removed one.
        // Refund before confirming, so a failed refund is retried.
        if (booking.ChargeAttempt > 0 || charges.Count > 1)
        {
            foreach (var extra in (await payments.FindSucceededAsync(reference)).Where(id => id != kept))
                await payments.RefundAsync(extra);
        }

        await store.ConfirmAsync(booking.Id);
    }

    private static IResult Error(int status, string error) => Results.Json(new { error }, statusCode: status);
}

/// <summary>
/// Finishes bookings left pending by a crash or a provider outage when the client does not come back,
/// so nobody stays charged without a booking and no seat stays held for ever.
/// </summary>
public sealed class PendingBookingReconciler(
    Store store, IServiceScopeFactory scopes, ILogger<PendingBookingReconciler> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                foreach (var id in await store.TakeStalePendingAsync(TimeSpan.FromSeconds(30)))
                {
                    if (stoppingToken.IsCancellationRequested) return;
                    await using var scope = scopes.CreateAsyncScope();
                    await scope.ServiceProvider.GetRequiredService<Bookings>().SettleAsync(id);
                }
            }
            catch (Exception e)
            {
                logger.LogError(e, "Reconciling pending bookings failed");
            }
        }
    }
}
