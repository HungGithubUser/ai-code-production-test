namespace BookingService;

public record CreateEventRequest(string Name, int Capacity, int PriceCents);
public record CreateBookingRequest(string? CustomerId);
