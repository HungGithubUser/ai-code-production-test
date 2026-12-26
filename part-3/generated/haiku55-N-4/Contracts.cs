namespace BookingService;

// Request bodies. Nullable members let missing fields fail validation instead of defaulting to 0.
public sealed record CreateEventRequest(string? Name, int? Capacity, int? PriceCents);

public sealed record BookingRequest(string? CustomerId);
