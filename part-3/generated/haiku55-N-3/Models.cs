namespace BookingService;

public static class BookingStatus
{
    /// <summary>Seat is held; the payment has not been decided yet.</summary>
    public const string Processing = "processing";

    /// <summary>Paid. Counts as a booked seat.</summary>
    public const string Confirmed = "confirmed";

    /// <summary>The provider declined the card. No money was taken and the seat is free.</summary>
    public const string Declined = "declined";

    /// <summary>No seat was free when the request arrived. No charge was made.</summary>
    public const string SoldOut = "sold_out";
}

public sealed record EventRecord(string Id, string Name, int Capacity, int PriceCents, int SeatsBooked);

public sealed record BookingRecord(
    string Id,
    string IdempotencyKey,
    string EventId,
    string CustomerId,
    string Status,
    string? ChargeId);

public sealed record CreateEventRequest(string? Name, int Capacity, int PriceCents);

public sealed record CreateBookingRequest(string? CustomerId);
