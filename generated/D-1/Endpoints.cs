using Microsoft.AspNetCore.Mvc;

namespace BookingService;

public sealed record CreateEventRequest(string? Name, int? Capacity, int? PriceCents);

public sealed record CreateBookingRequest(string? CustomerId);

public static class Endpoints
{
    // Keeps the values comfortably within what a PostgreSQL index entry can hold.
    private const int MaxIdentifierLength = 255;

    public static void MapBookingEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/events", CreateEventAsync);
        app.MapGet("/events/{eventId}", GetEventAsync);
        app.MapPost("/events/{eventId}/bookings", CreateBookingAsync);
    }

    private static async Task<IResult> CreateEventAsync(CreateEventRequest? request, BookingStore store)
    {
        if (request is not { Name: { } name, Capacity: int capacity and >= 0, PriceCents: int priceCents and >= 0 }
            || string.IsNullOrWhiteSpace(name) || name.Contains('\0'))
        {
            return Error(StatusCodes.Status400BadRequest, "invalid_request");
        }

        var id = await store.CreateEventAsync(name, capacity, priceCents);
        return Results.Json(new { eventId = id.ToString() }, statusCode: StatusCodes.Status201Created);
    }

    private static async Task<IResult> GetEventAsync(string eventId, BookingStore store)
    {
        var details = Guid.TryParse(eventId, out var id) ? await store.GetEventAsync(id) : null;
        if (details is null)
            return Error(StatusCodes.Status404NotFound, "not_found");

        return Results.Ok(new
        {
            eventId = details.Id.ToString(),
            name = details.Name,
            capacity = details.Capacity,
            priceCents = details.PriceCents,
            seatsBooked = details.SeatsBooked,
        });
    }

    // Deliberately takes no CancellationToken: a client that disconnects must not
    // interrupt a payment halfway.
    private static async Task<IResult> CreateBookingAsync(
        string eventId,
        [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
        CreateBookingRequest? request,
        BookingStore store,
        PaymentClient payments,
        HttpResponse response)
    {
        if (!IsValidIdentifier(idempotencyKey) || !IsValidIdentifier(request?.CustomerId))
            return Error(StatusCodes.Status400BadRequest, "invalid_request");

        if (!Guid.TryParse(eventId, out var id))
            return Error(StatusCodes.Status404NotFound, "not_found");

        var reservation = await store.ReserveAsync(id, request!.CustomerId!, idempotencyKey!);
        if (reservation.Outcome == ReserveOutcome.EventNotFound)
            return Error(StatusCodes.Status404NotFound, "not_found");
        if (reservation.Outcome == ReserveOutcome.SoldOut)
            return Error(StatusCodes.Status409Conflict, "sold_out");

        var booking = reservation.Booking!;
        switch (booking.Status)
        {
            case BookingStatus.Confirmed:
                return Confirmed(booking);
            case BookingStatus.Declined:
                return Declined();
        }

        // Pending: either new, or a retry of an attempt whose payment outcome is unknown.
        // Charging again is safe in both cases because the provider deduplicates on the booking id.
        var charge = booking.AmountCents == 0
            ? new ChargeResult(ChargeOutcome.Succeeded)
            : await payments.ChargeAsync(booking.Id, booking.CustomerId, booking.AmountCents);

        switch (charge.Outcome)
        {
            case ChargeOutcome.Succeeded:
                if (await store.TryConfirmAsync(booking.Id, charge.ChargeId))
                    return Confirmed(booking);

                // The seat was released while we were charging, so the money has to go back.
                await store.ScheduleRefundAsync(booking.Id);
                return Incomplete(response);

            case ChargeOutcome.Declined:
                return await store.TryDeclineAsync(booking.Id) ? Declined() : Confirmed(booking);

            default:
                // Stays pending: the seat is held until the client retries or the sweeper gives up.
                return Incomplete(response);
        }
    }

    private static bool IsValidIdentifier(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= MaxIdentifierLength && !value.Contains('\0');

    private static IResult Confirmed(Booking booking) => Results.Json(
        new
        {
            bookingId = booking.Id.ToString(),
            eventId = booking.EventId.ToString(),
            customerId = booking.CustomerId,
            status = "confirmed",
        },
        statusCode: StatusCodes.Status201Created);

    private static IResult Declined() => Error(StatusCodes.Status402PaymentRequired, "payment_declined");

    private static IResult Incomplete(HttpResponse response)
    {
        response.Headers.RetryAfter = "2";
        return Error(StatusCodes.Status503ServiceUnavailable, "booking_incomplete");
    }

    private static IResult Error(int statusCode, string error) => Results.Json(new { error }, statusCode: statusCode);
}
