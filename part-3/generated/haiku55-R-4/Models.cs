namespace BookingService;

public sealed record CreateEventRequest(string? Name, int? Capacity, long? PriceCents);

public sealed record CreateBookingRequest(string? CustomerId);

public sealed record EventView(string EventId, string Name, int Capacity, long PriceCents, int SeatsBooked);

/// <summary>An HTTP status and the JSON body to send with it.</summary>
public sealed record ApiResult(int StatusCode, object Body);
