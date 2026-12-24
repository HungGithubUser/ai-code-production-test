using System.Diagnostics;
using System.Text.Json;

namespace BookingService;

public sealed record CreateEventRequest(string? Name, int? Capacity, long? PriceCents);

public static class Endpoints
{
    private const int MaxKeyLength = 1000;

    /// <summary>How long a request waits for seats held by other payments before answering 503.</summary>
    private static readonly TimeSpan HeldSeatWait = TimeSpan.FromSeconds(5);

    public static void MapBookingEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/events", CreateEventAsync);
        app.MapGet("/events/{eventId}", GetEventAsync);
        app.MapPost("/events/{eventId}/bookings", CreateBookingAsync);
    }

    private static async Task<IResult> CreateEventAsync(CreateEventRequest request, BookingStore store)
    {
        if (string.IsNullOrWhiteSpace(request.Name) || request.Name.Contains('\0')
            || request.Capacity is not >= 0 || request.PriceCents is not > 0)
        {
            return Error(StatusCodes.Status400BadRequest, "invalid_request");
        }

        var id = await store.CreateEventAsync(request.Name, request.Capacity.Value, request.PriceCents.Value);
        return Results.Json(new { eventId = id.ToString() }, statusCode: StatusCodes.Status201Created);
    }

    private static async Task<IResult> GetEventAsync(string eventId, BookingStore store)
    {
        var found = Guid.TryParse(eventId, out var id) ? await store.FindEventAsync(id) : null;
        if (found is null)
            return Error(StatusCodes.Status404NotFound, "not_found");

        return Results.Json(new
        {
            eventId = found.Id.ToString(),
            name = found.Name,
            capacity = found.Capacity,
            priceCents = found.PriceCents,
            seatsBooked = found.SeatsBooked
        });
    }

    private static async Task<IResult> CreateBookingAsync(
        string eventId, HttpRequest request, BookingStore store, BookingProcessor processor)
    {
        var key = request.Headers["Idempotency-Key"].ToString();
        if (string.IsNullOrWhiteSpace(key) || key.Length > MaxKeyLength)
            return Error(StatusCodes.Status400BadRequest, "invalid_request");

        var customerId = await ReadCustomerIdAsync(request);

        // A known key wins over everything in this request.
        var existing = await store.FindByKeyAsync(key);
        if (existing is not null)
            return await ResumeAsync(existing, store, processor);

        if (customerId is null)
            return await ResumeAsync(
                await store.RecordRejectionAsync(key, BookingState.Invalid), store, processor);

        if (!Guid.TryParse(eventId, out var id))
            return await ResumeAsync(
                await store.RecordRejectionAsync(key, BookingState.NotFound), store, processor);

        var waited = Stopwatch.StartNew();
        while (true)
        {
            var leaseToken = Guid.NewGuid();
            var reservation = await store.ReserveAsync(key, id, customerId, leaseToken);
            switch (reservation.Status)
            {
                case ReservationStatus.Created:
                    return ToResult(await processor.ProcessAsync(reservation.Booking!, leaseToken, isNew: true));
                case ReservationStatus.Existing:
                    return await ResumeAsync(reservation.Booking!, store, processor);
                case ReservationStatus.EventNotFound:
                    return await ResumeAsync(
                        await store.RecordRejectionAsync(key, BookingState.NotFound), store, processor);
            }

            // All remaining seats are held by payments in progress. It is not sold out yet, and
            // "sold_out" would be stored for this key for good, so wait for them to settle.
            if (waited.Elapsed > HeldSeatWait)
                return Error(StatusCodes.Status503ServiceUnavailable, "try_again");
            await Task.Delay(100, request.HttpContext.RequestAborted);
        }
    }

    /// <summary>Answers from a stored row, first trying to finish it if it is still pending.</summary>
    private static async Task<IResult> ResumeAsync(Booking booking, BookingStore store, BookingProcessor processor)
    {
        if (booking.State == BookingState.Pending)
        {
            var leaseToken = Guid.NewGuid();
            var claimed = await store.TryClaimAsync(booking.Id, leaseToken);
            booking = claimed is not null
                ? await processor.ProcessAsync(claimed, leaseToken, isNew: false)
                // Someone else is working on it, or has just finished.
                : (await store.FindByKeyAsync(booking.IdempotencyKey))!;
        }

        return ToResult(booking);
    }

    private static IResult ToResult(Booking booking) => booking.State switch
    {
        BookingState.Confirmed => Results.Json(new
        {
            bookingId = booking.Id.ToString(),
            eventId = booking.EventId!.Value.ToString(),
            customerId = booking.CustomerId,
            status = "confirmed"
        }, statusCode: StatusCodes.Status201Created),
        BookingState.Declined => Error(StatusCodes.Status402PaymentRequired, "payment_declined"),
        BookingState.SoldOut => Error(StatusCodes.Status409Conflict, "sold_out"),
        BookingState.NotFound => Error(StatusCodes.Status404NotFound, "not_found"),
        BookingState.Invalid => Error(StatusCodes.Status400BadRequest, "invalid_request"),
        _ => Error(StatusCodes.Status503ServiceUnavailable, "try_again")
    };

    private static IResult Error(int status, string error) => Results.Json(new { error }, statusCode: status);

    private static async Task<string?> ReadCustomerIdAsync(HttpRequest request)
    {
        try
        {
            using var body = await JsonDocument.ParseAsync(
                request.Body, cancellationToken: request.HttpContext.RequestAborted);

            if (body.RootElement.ValueKind != JsonValueKind.Object
                || !body.RootElement.TryGetProperty("customerId", out var property)
                || property.ValueKind != JsonValueKind.String)
            {
                return null;
            }

            var customerId = property.GetString();
            return string.IsNullOrWhiteSpace(customerId) || customerId.Contains('\0') ? null : customerId;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
