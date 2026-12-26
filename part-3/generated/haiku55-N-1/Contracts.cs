namespace BookingService;

public sealed record CreateEventRequest(string? Name, int? Capacity, long? PriceCents);

public sealed record BookingRequest(string? CustomerId);

internal static class Responses
{
    public static IResult Respond(int statusCode, object body) => Results.Json(body, statusCode: statusCode);
}
