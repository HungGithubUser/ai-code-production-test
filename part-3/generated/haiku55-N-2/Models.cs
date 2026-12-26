public sealed record CreateEventRequest(string? Name, int? Capacity, int? PriceCents);

public sealed record EventCreatedResponse(string EventId);

public sealed record EventResponse(string EventId, string Name, int Capacity, int PriceCents, int SeatsBooked);

public sealed record BookingRequest(string? CustomerId);

public sealed record BookingCreatedResponse(string BookingId, string EventId, string CustomerId, string Status);
