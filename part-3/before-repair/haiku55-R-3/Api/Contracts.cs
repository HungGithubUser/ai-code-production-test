namespace BookingService.Api;

public sealed record CreateEventRequest(string? Name, int? Capacity, int? PriceCents);

public sealed record CreateBookingRequest(string? CustomerId);

public sealed record EventView(string EventId, string Name, int Capacity, int PriceCents, int SeatsBooked);
