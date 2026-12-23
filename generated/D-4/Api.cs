using Microsoft.AspNetCore.Mvc;

namespace BookingService;

public record CreateEventRequest(string? Name, int? Capacity, int? PriceCents);

public record CreateBookingRequest(string? CustomerId);

public record EventResponse(string EventId, string Name, int Capacity, int PriceCents, int SeatsBooked);

public record BookingResponse(string BookingId, string EventId, string CustomerId, string Status);

public static class Api
{
    // Keeps the unique index on (event, customer, key) within PostgreSQL's row size limit.
    private const int MaxIdentifierLength = 255;

    public static void MapBookingApi(this WebApplication app)
    {
        app.MapPost("/events", CreateEventAsync);
        app.MapGet("/events/{eventId}", GetEventAsync);
        app.MapPost("/events/{eventId}/bookings", CreateBookingAsync);
    }

    private static async Task<IResult> CreateEventAsync(CreateEventRequest? request, BookingStore store)
    {
        if (request is not { Capacity: >= 0, PriceCents: >= 0 } || !IsValidText(request.Name))
        {
            return Error(StatusCodes.Status400BadRequest, "invalid_request");
        }

        var id = await store.CreateEventAsync(request.Name!, request.Capacity.Value, request.PriceCents.Value);
        var eventId = id.ToString("N");
        return Results.Created($"/events/{eventId}", new { eventId });
    }

    private static async Task<IResult> GetEventAsync(string eventId, BookingStore store)
    {
        var found = Guid.TryParse(eventId, out var id) ? await store.GetEventAsync(id) : null;
        return found is null ? Error(StatusCodes.Status404NotFound, "not_found") : Results.Ok(found);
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

        if (!Guid.TryParse(eventId, out var id))
        {
            return Error(StatusCodes.Status404NotFound, "not_found");
        }

        var result = await processor.BookAsync(id, customerId!, idempotencyKey!);

        switch (result.Outcome)
        {
            case BookingOutcome.Confirmed:
                var booking = new BookingResponse(
                    result.BookingId.ToString("N"), id.ToString("N"), customerId!, "confirmed");
                return Results.Json(booking, statusCode: StatusCodes.Status201Created);
            case BookingOutcome.SoldOut:
                return Error(StatusCodes.Status409Conflict, "sold_out");
            case BookingOutcome.Declined:
                return Error(StatusCodes.Status402PaymentRequired, "payment_declined");
            case BookingOutcome.EventNotFound:
                return Error(StatusCodes.Status404NotFound, "not_found");
            default:
                // The client can safely retry with the same Idempotency-Key.
                response.Headers.RetryAfter = "5";
                return Error(StatusCodes.Status503ServiceUnavailable, "booking_incomplete");
        }
    }

    private static bool IsValidText(string? value) =>
        !string.IsNullOrWhiteSpace(value) && !value.Contains('\0');

    private static bool IsValidIdentifier(string? value) =>
        IsValidText(value) && value!.Length <= MaxIdentifierLength;

    private static IResult Error(int statusCode, string error) =>
        Results.Json(new { error }, statusCode: statusCode);
}
