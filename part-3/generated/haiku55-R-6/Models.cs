namespace BookingService;

/// <summary>Status of a booking row in the database.</summary>
public enum BookingStatus
{
    /// <summary>Seat reserved; payment not yet known to be successful.</summary>
    Pending,
    /// <summary>Payment succeeded; seat is taken.</summary>
    Confirmed,
    /// <summary>Payment declined; seat released.</summary>
    Declined,
    /// <summary>No seat was free when the request arrived.</summary>
    SoldOut
}

public sealed record BookingRecord(
    Guid BookingId,
    Guid EventId,
    string CustomerId,
    string IdempotencyKey,
    BookingStatus Status,
    string? ChargeId);

public sealed record EventView(
    string EventId,
    string Name,
    int Capacity,
    long PriceCents,
    int SeatsBooked);

public enum BookingOutcome
{
    Confirmed,
    SoldOut,
    PaymentDeclined,
    /// <summary>Outcome unknown or a dependency failed; the client should retry with the same key.</summary>
    Incomplete,
    EventNotFound,
    /// <summary>The Idempotency-Key was already used for a different event or customer.</summary>
    KeyReused
}

public sealed record BookingResult(BookingOutcome Outcome, BookingRecord? Booking = null);

// ---- HTTP contract (camelCase via JsonSerializerDefaults.Web) ----

public sealed record CreateEventRequest(string? Name, int? Capacity, long? PriceCents);

public sealed record CreateEventResponse(string EventId);

public sealed record BookingRequest(string? CustomerId);

public sealed record BookingResponse(string BookingId, string EventId, string CustomerId, string Status);

public sealed record ErrorResponse(string Error);
