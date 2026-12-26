public sealed record CreateEventRequest(string? Name, int? Capacity, int? PriceCents);

public sealed record BookingRequest(string? CustomerId);

public sealed record EventView(string EventId, string Name, int Capacity, int PriceCents, int SeatsBooked);

public sealed record BookingResponse(string BookingId, string EventId, string CustomerId, string Status);
