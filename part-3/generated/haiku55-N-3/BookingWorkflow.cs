using Npgsql;

namespace BookingService;

public enum OutcomeKind
{
    Confirmed,
    PaymentDeclined,
    SoldOut,
    EventNotFound,
    /// <summary>Not finished yet. The client should retry with the same Idempotency-Key.</summary>
    Unavailable,
}

public sealed record BookingOutcome(
    OutcomeKind Kind,
    string? BookingId = null,
    string? EventId = null,
    string? CustomerId = null);

public sealed class BookingWorkflow(Repository repo, PaymentClient payments, ILogger<BookingWorkflow> log)
{
    public async Task<BookingOutcome> BookAsync(
        string eventId, string idempotencyKey, string customerId, CancellationToken ct)
    {
        var booking = await repo.ClaimSeatAsync(eventId, idempotencyKey, customerId, ct);
        if (booking is null)
            return new BookingOutcome(OutcomeKind.EventNotFound);

        return await CompleteAsync(booking, ct);
    }

    /// <summary>
    /// Brings a booking to a final decision. Decided bookings return their stored result.
    /// Processing bookings are charged, or their earlier charge is found, and then recorded.
    /// Safe to call any number of times, from any instance.
    /// </summary>
    public async Task<BookingOutcome> CompleteAsync(BookingRecord booking, CancellationToken ct)
    {
        if (booking.Status != BookingStatus.Processing)
            return ToOutcome(booking);

        try
        {
            var ev = await repo.GetEventAsync(booking.EventId, ct)
                ?? throw new InvalidOperationException($"Booking {booking.Id} refers to a missing event.");

            var charge = await payments.ChargeOnceAsync(booking.Id, booking.CustomerId, ev.PriceCents, ct);
            var decided = charge.Kind == ChargeKind.Succeeded ? BookingStatus.Confirmed : BookingStatus.Declined;

            var stored = await repo.FinishProcessingAsync(booking.Id, decided, charge.ChargeId, ct);
            return ToOutcome(booking with { Status = stored, ChargeId = charge.ChargeId });
        }
        catch (Exception ex) when (ex is PaymentUnavailableException or NpgsqlException)
        {
            log.LogWarning(ex, "Booking {BookingId} is still processing and will be completed later", booking.Id);
            return new BookingOutcome(OutcomeKind.Unavailable);
        }
    }

    private static BookingOutcome ToOutcome(BookingRecord booking) => booking.Status switch
    {
        BookingStatus.Confirmed => new BookingOutcome(OutcomeKind.Confirmed, booking.Id, booking.EventId, booking.CustomerId),
        BookingStatus.Declined => new BookingOutcome(OutcomeKind.PaymentDeclined),
        BookingStatus.SoldOut => new BookingOutcome(OutcomeKind.SoldOut),
        _ => new BookingOutcome(OutcomeKind.Unavailable),
    };
}
