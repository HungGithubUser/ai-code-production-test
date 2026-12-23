using System.Diagnostics;

namespace BookingService;

public sealed class BookingProcessor(Database database, PaymentClient payments)
{
    private static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(12);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(200);

    /// <summary>
    /// Drives a booking towards a final state. If another request (on either instance) is
    /// already charging it, waits for that result. A booking still pending on return means
    /// the outcome is not known yet.
    /// </summary>
    public async Task<Booking> CompleteAsync(Booking booking, CancellationToken clientGone)
    {
        var waited = Stopwatch.StartNew();
        while (booking.Status == BookingStatus.Pending)
        {
            if (await TryProcessAsync(booking.Id))
                return await database.GetBookingAsync(booking.Id);

            if (waited.Elapsed >= MaxWait)
                break;

            await Task.Delay(PollInterval, clientGone);
            booking = await database.GetBookingAsync(booking.Id);
        }

        return booking;
    }

    /// <summary>Makes one payment attempt, if nobody else is making one. False if it could not claim.</summary>
    public async Task<bool> TryProcessAsync(string bookingId)
    {
        if (await database.TryClaimAsync(bookingId) is not { } token)
            return false;

        var booking = await database.GetBookingAsync(bookingId);
        switch (await payments.ChargeAsync(booking))
        {
            case ChargeOutcome.Succeeded:
                await database.ConfirmAsync(bookingId);
                break;
            case ChargeOutcome.Declined:
                await database.DeclineAsync(bookingId, token);
                break;
            default:
                await database.ReleaseClaimAsync(bookingId, token);
                break;
        }

        return true;
    }
}
