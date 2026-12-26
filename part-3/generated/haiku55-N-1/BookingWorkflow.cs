namespace BookingService;

public enum BookingResultKind
{
    Confirmed,
    SoldOut,
    PaymentDeclined,
    Expired,
    EventNotFound,
    KeyReused,
}

public sealed record BookingResult(BookingResultKind Kind, BookingRecord? Booking);

/// <summary>
/// Booking flow. A seat is reserved in the database first, then the customer is charged with the
/// booking id as the provider Idempotency-Key and reference. Any retry or sweep of the same booking
/// therefore reuses one charge.
/// </summary>
public sealed class BookingWorkflow(Repository repository, PaymentProvider payments, ILogger<BookingWorkflow> logger)
{
    /// <summary>
    /// A reservation older than this is resolved by the sweeper. It must be well above the payment
    /// HTTP timeout, so no charge request for the booking can still be in flight when it expires.
    /// </summary>
    public static readonly TimeSpan ReservationTimeout = TimeSpan.FromMinutes(2);

    public async Task<BookingResult> BookAsync(string eventId, string customerId, string idempotencyKey)
    {
        var booking = await repository.ReserveSeatAsync(eventId, customerId, idempotencyKey, CancellationToken.None);
        if (booking is null)
            return new BookingResult(BookingResultKind.EventNotFound, null);

        if (booking.EventId != eventId || booking.CustomerId != customerId)
            return new BookingResult(BookingResultKind.KeyReused, null);

        return booking.Status == "reserved"
            ? await ChargeAsync(booking)
            : ForStatus(booking);
    }

    private async Task<BookingResult> ChargeAsync(BookingRecord booking)
    {
        ChargeResult charge;
        try
        {
            charge = await payments.ChargeAsync(
                booking.CustomerId, booking.AmountCents, booking.BookingId, booking.BookingId, CancellationToken.None);
        }
        catch (PaymentUnavailableException ex)
        {
            // Outcome unknown. The booking stays reserved; a retry with the same key, or the sweeper, resolves it.
            logger.LogWarning(ex, "Charge for booking {BookingId} is unresolved", booking.BookingId);
            throw;
        }

        if (charge.Outcome == ChargeOutcome.Declined)
        {
            await repository.MarkDeclinedAsync(booking.BookingId, CancellationToken.None);
            return ForStatus(await LoadAsync(booking.BookingId));
        }

        if (await repository.ConfirmAsync(booking.BookingId, charge.ChargeId!, CancellationToken.None))
        {
            return new BookingResult(
                BookingResultKind.Confirmed,
                booking with { Status = "confirmed", ChargeId = charge.ChargeId });
        }

        // The reservation was no longer 'reserved', so it was expired while we were charging.
        // The customer has been charged for a booking that will not exist: refund it.
        var current = await LoadAsync(booking.BookingId);
        if (current.Status == "expired")
        {
            await ReconcileExpiredAsync(booking.BookingId, CancellationToken.None);
        }
        return ForStatus(current);
    }

    /// <summary>
    /// Resolves reservations left behind by lost responses or crashes, and refunds charges that
    /// belong to expired bookings. Safe to run on several instances at once.
    /// </summary>
    public async Task SweepAsync(CancellationToken ct)
    {
        var cutoff = DateTimeOffset.UtcNow - ReservationTimeout;

        foreach (var stale in await repository.FindStaleReservationsAsync(cutoff, 100, ct))
        {
            try
            {
                await ResolveStaleReservationAsync(stale.BookingId, cutoff, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Could not resolve stale booking {BookingId}; will retry", stale.BookingId);
            }
        }

        foreach (var expired in await repository.FindUnreconciledExpiredAsync(100, ct))
        {
            await ReconcileExpiredAsync(expired.BookingId, ct);
        }
    }

    private async Task ResolveStaleReservationAsync(string bookingId, DateTimeOffset cutoff, CancellationToken ct)
    {
        // A charge can exist even though the request that made it never recorded the outcome.
        // The seat is still held for this booking, so confirm it instead of releasing it.
        var charges = await payments.ListChargesAsync(bookingId, ct);
        var succeeded = charges.FirstOrDefault(c => c.Status == "succeeded");
        if (succeeded is not null)
        {
            if (await repository.ConfirmAsync(bookingId, succeeded.ChargeId, ct))
                logger.LogInformation("Confirmed booking {BookingId} from an unrecorded charge", bookingId);
            return;
        }

        // No charge found: release the seat. A charge that shows up later is refunded by the
        // reconcile pass in the same sweep.
        if (await repository.ExpireAsync(bookingId, cutoff, ct))
            logger.LogInformation("Expired stale booking {BookingId}", bookingId);
    }

    /// <summary>Refunds every succeeded charge for an expired booking. Returns false if it must be retried.</summary>
    private async Task<bool> ReconcileExpiredAsync(string bookingId, CancellationToken ct)
    {
        try
        {
            var charges = await payments.ListChargesAsync(bookingId, ct);
            foreach (var charge in charges.Where(c => c.Status == "succeeded"))
            {
                await payments.RefundAsync(charge.ChargeId, ct);
                logger.LogInformation("Refunded charge {ChargeId} of expired booking {BookingId}", charge.ChargeId, bookingId);
            }

            await repository.MarkReconciledAsync(bookingId, ct);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not reconcile expired booking {BookingId}; will retry", bookingId);
            return false;
        }
    }

    private async Task<BookingRecord> LoadAsync(string bookingId) =>
        await repository.GetBookingAsync(bookingId, CancellationToken.None)
        ?? throw new InvalidOperationException($"Booking {bookingId} disappeared.");

    private static BookingResult ForStatus(BookingRecord booking) => booking.Status switch
    {
        "confirmed" => new BookingResult(BookingResultKind.Confirmed, booking),
        "sold_out" => new BookingResult(BookingResultKind.SoldOut, booking),
        "declined" => new BookingResult(BookingResultKind.PaymentDeclined, booking),
        "expired" => new BookingResult(BookingResultKind.Expired, booking),
        _ => throw new InvalidOperationException($"Booking {booking.BookingId} is in unexpected state '{booking.Status}'."),
    };
}
