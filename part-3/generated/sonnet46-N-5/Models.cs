namespace BookingService;

record CreateEventRequest(string? Name, int Capacity, int PriceCents);
record CreateBookingRequest(string? CustomerId);

record EventEntity(Guid Id, int Capacity, int PriceCents);
record EventWithSeats(Guid Id, string Name, int Capacity, int PriceCents, long SeatsBooked);
record BookingEntity(Guid Id, Guid EventId, string CustomerId, string Status, string? ChargeId);
