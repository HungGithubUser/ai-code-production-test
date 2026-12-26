namespace BookingService;

// ── DB row types (Dapper) ────────────────────────────────────────────────────

internal sealed class DbEvent
{
    public Guid   EventId    { get; set; }
    public string Name       { get; set; } = "";
    public int    Capacity   { get; set; }
    public int    PriceCents { get; set; }
}

internal sealed class DbBooking
{
    public Guid    BookingId      { get; set; }
    public Guid    EventId        { get; set; }
    public string  CustomerId     { get; set; } = "";
    public string  Status         { get; set; } = "";
    public int     AmountCents    { get; set; }
    public string? ChargeId       { get; set; }
    public int?    ResponseStatus { get; set; }
    public string? ResponseBody   { get; set; }
}

// ── API request bodies ───────────────────────────────────────────────────────

internal sealed class CreateEventRequest
{
    public string? Name       { get; set; }
    public int     Capacity   { get; set; }
    public int     PriceCents { get; set; }
}

internal sealed class BookingRequest
{
    public string? CustomerId { get; set; }
}

// ── API response bodies ──────────────────────────────────────────────────────

internal sealed record CreateEventResponse(string EventId);

internal sealed record GetEventResponse(
    string EventId,
    string Name,
    int    Capacity,
    int    PriceCents,
    int    SeatsBooked);

internal sealed record BookingConfirmedResponse(
    string BookingId,
    string EventId,
    string CustomerId,
    string Status);

internal sealed record ErrorResponse(string Error);
