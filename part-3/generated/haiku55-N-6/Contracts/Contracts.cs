namespace BookingService.Contracts;

public sealed record CreateEventRequest(string? Name, int? Capacity, int? PriceCents);

public sealed record CreateEventResponse(Guid EventId);

public sealed record EventResponse(Guid EventId, string Name, int Capacity, int PriceCents, int SeatsBooked);

public sealed record BookingRequest(string? CustomerId);

public sealed record BookingCreatedResponse(Guid BookingId, Guid EventId, string CustomerId, string Status);
