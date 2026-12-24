using System.Diagnostics;

namespace BookingService;

public sealed class Bookings(Store store, PaymentClient payments, ILogger<Bookings> logger)
{
    private static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(100);

    public async Task<IResult> BookAsync(string key, Guid? eventId, string customerId)
    {
        var waited = Stopwatch.StartNew();
        while (true)
        {
            var booking = await TryAdvanceAsync(key, eventId, customerId);
            if (booking is not null && booking.Status != BookingStatus.Pending)
                return ToResult(booking);

            // Someone else is paying, either for this key or for the last seats. Wait for the outcome.
            if (waited.Elapsed >= MaxWait)
                return Unavailable();
            await Task.Delay(PollInterval);
        }
    }

    /// <summary>Charges a pending booking that the caller has leased, and records the outcome.</summary>
    public async Task SettleAsync(Booking booking)
    {
        try
        {
            if (booking.AmountCents == 0)
            {
                await store.CompleteAsync(booking.Id, BookingStatus.Confirmed, chargeId: null);
                return;
            }

            var charge = await payments.ChargeAsync(booking);
            await store.CompleteAsync(
                booking.Id,
                charge.Succeeded ? BookingStatus.Confirmed : BookingStatus.Declined,
                charge.ChargeId);
        }
        catch
        {
            // The customer may or may not have been charged, so the seat stays held. A retry by the
            // client or the recovery worker repeats the charge with the same key and finds out.
            try
            {
                await store.ReleaseAsync(booking.Id);
            }
            catch (Exception e)
            {
                logger.LogWarning(e, "Could not release booking {BookingId}; its lease will expire", booking.Id);
            }
            throw;
        }
    }

    private async Task<Booking?> TryAdvanceAsync(string key, Guid? eventId, string customerId)
    {
        var booking = await store.FindByKeyAsync(key);
        if (booking is null)
        {
            booking = await store.TryRecordAsync(key, eventId, customerId);
            if (booking is null || booking.Status != BookingStatus.Pending)
                return booking;
        }
        else if (booking.Status != BookingStatus.Pending || !await store.TryClaimAsync(booking.Id))
        {
            return booking;
        }

        try
        {
            await SettleAsync(booking);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
        {
            logger.LogWarning(e, "Payment outcome unknown for booking {BookingId}", booking.Id);
            throw new PaymentUnavailableException(e);
        }

        return await store.FindByKeyAsync(key);
    }

    public static IResult Unavailable() => Results.Json(new { error = "unavailable" }, statusCode: 503);

    private static IResult ToResult(Booking booking) => booking.Status switch
    {
        BookingStatus.Confirmed => Results.Json(new
        {
            bookingId = booking.Id.ToString(),
            eventId = booking.EventId!.Value.ToString(),
            customerId = booking.CustomerId,
            status = "confirmed"
        }, statusCode: 201),
        BookingStatus.Declined => Results.Json(new { error = "payment_declined" }, statusCode: 402),
        BookingStatus.SoldOut => Results.Json(new { error = "sold_out" }, statusCode: 409),
        BookingStatus.EventNotFound => Results.Json(new { error = "event_not_found" }, statusCode: 404),
        _ => throw new InvalidOperationException($"No result for status {booking.Status}")
    };
}

public sealed class PaymentUnavailableException(Exception inner)
    : Exception("The payment outcome is unknown", inner);

/// <summary>
/// Finishes bookings whose request failed or whose instance died between holding the seat and recording
/// the payment, so that no customer stays charged without a booking and no seat stays held.
/// </summary>
public sealed class RecoveryWorker(Store store, IServiceScopeFactory scopes, ILogger<RecoveryWorker> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                var abandoned = await store.ClaimAbandonedAsync(10, stoppingToken);
                await Task.WhenAll(abandoned.Select(SettleAsync));
            }
            catch (Exception e) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError(e, "Booking recovery failed");
            }
        }
    }

    private async Task SettleAsync(Booking booking)
    {
        try
        {
            using var scope = scopes.CreateScope();
            await scope.ServiceProvider.GetRequiredService<Bookings>().SettleAsync(booking);
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "Could not recover booking {BookingId}; will try again", booking.Id);
        }
    }
}
