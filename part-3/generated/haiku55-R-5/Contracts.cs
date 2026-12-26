public sealed record CreateEventRequest(string? Name, int Capacity, int PriceCents);

public sealed record CreateBookingRequest(string? CustomerId);
