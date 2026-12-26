namespace BookingService.Bookings;

public static class BookingStatus
{
    /// <summary>Seat held; payment not settled yet.</summary>
    public const string Reserved = "reserved";

    /// <summary>Paid and holding a seat.</summary>
    public const string Confirmed = "confirmed";

    /// <summary>Card declined; no seat, no charge.</summary>
    public const string Declined = "declined";

    /// <summary>No seat was free; any charge was refunded. Final.</summary>
    public const string SoldOut = "sold_out";

    /// <summary>
    /// Seat released because no charge was found after the stale period. If a charge still
    /// exists (ChargeId set), it is pending a refund.
    /// </summary>
    public const string Abandoned = "abandoned";
}

public sealed record BookingRecord(
    Guid Id,
    Guid EventId,
    string CustomerId,
    string IdempotencyKey,
    string Status,
    string? ChargeId,
    int PriceCents,
    int Capacity);

public sealed record EventRow(int Capacity, int PriceCents);

public enum BookingOutcome
{
    Confirmed,
    Declined,
    SoldOut,
    EventNotFound,
    KeyMismatch,

    /// <summary>Seat held; the payment step still has to run.</summary>
    Pending,
}

public sealed record BookingResult(BookingOutcome Outcome, BookingRecord? Booking);
