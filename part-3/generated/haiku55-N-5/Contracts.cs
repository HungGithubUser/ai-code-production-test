namespace BookingService.Contracts;

// Request and response bodies of the public API. Property names are camelCased by the default ASP.NET Core JSON options.

public sealed record CreateEventRequest(string? Name, int? Capacity, int? PriceCents);

public sealed record EventResponse(string EventId, string Name, int Capacity, int PriceCents, int SeatsBooked);

public sealed record BookingRequest(string? CustomerId);

public sealed record BookingResponse(string BookingId, string EventId, string CustomerId, string Status);
