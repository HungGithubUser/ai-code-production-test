using Microsoft.AspNetCore.Mvc;

namespace BookingService;

public sealed record CreateEventRequest(string? Name, int? Capacity, long? PriceCents);

public sealed record CreateBookingRequest(string? CustomerId);

public static class Endpoints
{
    // Keeps the unique index entry within PostgreSQL's size limit.
    private const int MaxIdentifierLength = 255;

    public static void MapBookingApi(this WebApplication app)
    {
        app.MapPost("/events", CreateEventAsync);
        app.MapGet("/events/{eventId}", GetEventAsync);
        app.MapPost("/events/{eventId}/bookings", CreateBookingAsync);
    }

    private static async Task<IResult> CreateEventAsync(CreateEventRequest? request, BookingStore store)
    {
        if (request is not { Name: { } name, Capacity: { } capacity, PriceCents: { } price }
            || string.IsNullOrWhiteSpace(name) || name.Contains('\0') || capacity < 0 || price < 0)
        {
            return Error(StatusCodes.Status400BadRequest, "invalid_request");
        }

        var id = Guid.NewGuid();
        await store.CreateEventAsync(id, name, capacity, price);
        return Results.Created($"/events/{id:D}", new { eventId = id.ToString("D") });
    }

    private static async Task<IResult> GetEventAsync(string eventId, BookingStore store)
    {
        var found = Guid.TryParse(eventId, out var id) ? await store.GetEventAsync(id) : null;
        return found is null
            ? Error(StatusCodes.Status404NotFound, "not_found")
            : Results.Ok(new
            {
                eventId = found.Id.ToString("D"),
                name = found.Name,
                capacity = found.Capacity,
                priceCents = found.PriceCents,
                seatsBooked = found.SeatsBooked,
            });
    }

    private static async Task<IResult> CreateBookingAsync(
        string eventId,
        [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
        CreateBookingRequest? request,
        BookingProcessor processor,
        HttpResponse response)
    {
        var customerId = request?.CustomerId;
        if (!IsValidIdentifier(idempotencyKey) || !IsValidIdentifier(customerId))
        {
            return Error(StatusCodes.Status400BadRequest, "invalid_request");
        }

        var booking = Guid.TryParse(eventId, out var id)
            ? await processor.BookAsync(id, customerId!, idempotencyKey!)
            : null;

        switch (booking?.Status)
        {
            case null:
                return Error(StatusCodes.Status404NotFound, "not_found");
            case BookingStatus.Confirmed:
                return Results.Json(new
                {
                    bookingId = booking.Id.ToString("D"),
                    eventId = booking.EventId.ToString("D"),
                    customerId = booking.CustomerId,
                    status = booking.Status,
                }, statusCode: StatusCodes.Status201Created);
            case BookingStatus.SoldOut:
                return Error(StatusCodes.Status409Conflict, "sold_out");
            case BookingStatus.Declined:
                return Error(StatusCodes.Status402PaymentRequired, "payment_declined");
            case BookingStatus.Expired:
                return Error(StatusCodes.Status503ServiceUnavailable, "booking_expired");
            default:
                // Outcome not known yet: retrying with the same key is safe.
                response.Headers.RetryAfter = "5";
                return Error(StatusCodes.Status503ServiceUnavailable, "booking_pending");
        }
    }

    private static bool IsValidIdentifier(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= MaxIdentifierLength && !value.Contains('\0');

    private static IResult Error(int status, string code) => Results.Json(new { error = code }, statusCode: status);
}
