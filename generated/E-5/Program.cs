using BookingService;
using Microsoft.AspNetCore.Mvc;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("Postgres")
    ?? throw new InvalidOperationException("Configuration key ConnectionStrings:Postgres is missing.");

builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(connectionString));
builder.Services.AddSingleton<BookingStore>();
builder.Services.AddSingleton<PaymentProvider>();
builder.Services.AddSingleton<BookingProcessor>();
builder.Services.AddHostedService<Reconciler>();

var app = builder.Build();

await app.Services.GetRequiredService<BookingStore>().CreateSchemaAsync();
// Fail at startup, not on the first booking, when the provider is not configured.
app.Services.GetRequiredService<PaymentProvider>();

app.MapPost("/events", async ([FromBody] CreateEventRequest? request, BookingStore store) =>
{
    if (request is not { Capacity: >= 0, PriceCents: >= 0 }
        || string.IsNullOrWhiteSpace(request.Name) || request.Name.Contains('\0'))
    {
        return Error(StatusCodes.Status400BadRequest, "invalid_request");
    }

    var id = await store.CreateEventAsync(request.Name, request.Capacity.Value, request.PriceCents.Value);
    return Results.Json(new { eventId = id.ToString() }, statusCode: StatusCodes.Status201Created);
});

app.MapGet("/events/{eventId}", async (string eventId, BookingStore store) =>
    Guid.TryParse(eventId, out var id) && await store.GetEventAsync(id) is { } found
        ? Results.Ok(found)
        : Results.NotFound());

app.MapPost("/events/{eventId}/bookings", async (
    string eventId,
    [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
    [FromBody] CreateBookingRequest? request,
    BookingProcessor processor,
    HttpResponse response) =>
{
    if (!IsValidText(idempotencyKey) || !IsValidText(request?.CustomerId))
    {
        return Error(StatusCodes.Status400BadRequest, "invalid_request");
    }

    var booking = Guid.TryParse(eventId, out var id)
        ? await processor.BookAsync(id, request!.CustomerId!, idempotencyKey!)
        : null;

    switch (booking?.Status)
    {
        case null:
            return Results.NotFound();
        case BookingStatus.Confirmed:
            return Results.Json(
                new
                {
                    bookingId = booking.Id.ToString(),
                    eventId = booking.EventId.ToString(),
                    customerId = booking.CustomerId,
                    status = BookingStatus.Confirmed,
                },
                statusCode: StatusCodes.Status201Created);
        case BookingStatus.SoldOut:
            return Error(StatusCodes.Status409Conflict, "sold_out");
        case BookingStatus.Declined:
            return Error(StatusCodes.Status402PaymentRequired, "payment_declined");
        case BookingStatus.Cancelled:
            // Final for this key: a new attempt needs a new key.
            return Error(StatusCodes.Status503ServiceUnavailable, "booking_expired");
        default:
            // Pending: retrying with the same key is safe.
            response.Headers.RetryAfter = "5";
            return Error(StatusCodes.Status503ServiceUnavailable, "payment_pending");
    }
});

app.Run();

static IResult Error(int status, string code) => Results.Json(new { error = code }, statusCode: status);

// The length limit keeps the unique index within PostgreSQL's row size; text cannot hold NUL.
static bool IsValidText(string? value) =>
    !string.IsNullOrWhiteSpace(value) && value.Length <= 255 && !value.Contains('\0');

internal sealed record CreateEventRequest(string? Name, int? Capacity, int? PriceCents);

internal sealed record CreateBookingRequest(string? CustomerId);
