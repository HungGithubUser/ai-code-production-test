using BookingService;
using Microsoft.AspNetCore.Mvc;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

string Required(string key) =>
    builder.Configuration[key] is { Length: > 0 } value
        ? value
        : throw new InvalidOperationException($"Configuration key '{key}' is missing.");

var connectionString = Required("ConnectionStrings:Postgres");
var paymentsBaseUrl = new Uri(Required("Payments:BaseUrl").TrimEnd('/') + "/");

builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(connectionString));
builder.Services.AddSingleton(services => new PaymentClient(
    new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(2) })
    {
        BaseAddress = paymentsBaseUrl,
        Timeout = PaymentClient.Timeout
    },
    services.GetRequiredService<ILogger<PaymentClient>>()));
builder.Services.AddSingleton<BookingStore>();
builder.Services.AddSingleton<BookingProcessor>();
builder.Services.AddHostedService<PendingBookingRecovery>();

var app = builder.Build();

await app.Services.GetRequiredService<BookingStore>().InitializeAsync();

app.MapPost("/events", async (CreateEventRequest request, BookingStore store) =>
{
    if (!Input.IsText(request.Name) || request.Capacity is not >= 0 || request.PriceCents is not >= 0)
        return Error("invalid_request", StatusCodes.Status400BadRequest);

    var eventId = Guid.NewGuid().ToString("N");
    await store.CreateEventAsync(eventId, request.Name!, request.Capacity.Value, request.PriceCents.Value);
    return Results.Created($"/events/{eventId}", new { eventId });
});

app.MapGet("/events/{eventId}", async (string eventId, BookingStore store) =>
{
    var found = Input.IsText(eventId) ? await store.GetEventAsync(eventId) : null;
    return found is null ? Error("not_found", StatusCodes.Status404NotFound) : Results.Ok(found);
});

app.MapPost("/events/{eventId}/bookings", async (
    string eventId,
    [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
    BookingRequest? request,
    BookingProcessor processor) =>
{
    // The key is part of a unique index, which limits how long it can be.
    if (!Input.IsText(idempotencyKey) || idempotencyKey!.Length > 512 || !Input.IsText(request?.CustomerId))
        return Error("invalid_request", StatusCodes.Status400BadRequest);
    if (!Input.IsText(eventId))
        return Error("not_found", StatusCodes.Status404NotFound);

    var booking = await processor.BookAsync(idempotencyKey, eventId, request!.CustomerId!);

    return booking.Status switch
    {
        BookingStatus.Confirmed => Results.Json(
            new
            {
                bookingId = booking.Id,
                eventId = booking.EventId,
                customerId = booking.CustomerId,
                status = booking.Status
            },
            statusCode: StatusCodes.Status201Created),
        BookingStatus.SoldOut => Error("sold_out", StatusCodes.Status409Conflict),
        BookingStatus.Declined => Error("payment_declined", StatusCodes.Status402PaymentRequired),
        BookingStatus.UnknownEvent => Error("not_found", StatusCodes.Status404NotFound),
        // Still pending: the client retries with the same key.
        _ => Error("booking_not_completed", StatusCodes.Status503ServiceUnavailable)
    };
});

app.Run();

static IResult Error(string error, int statusCode) => Results.Json(new { error }, statusCode: statusCode);

record CreateEventRequest(string? Name, int? Capacity, int? PriceCents);

record BookingRequest(string? CustomerId);

static class Input
{
    // PostgreSQL text cannot contain NUL characters.
    public static bool IsText(string? value) => !string.IsNullOrWhiteSpace(value) && !value.Contains('\0');
}
