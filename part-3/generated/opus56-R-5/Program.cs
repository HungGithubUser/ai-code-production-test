using BookingService;
using Microsoft.AspNetCore.Mvc;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

var connectionString = Required("ConnectionStrings:Postgres");
var paymentsBaseUrl = new Uri(Required("Payments:BaseUrl").TrimEnd('/') + "/");

// Malformed JSON is a plain 400 in every environment.
builder.Services.Configure<RouteHandlerOptions>(o => o.ThrowOnBadRequest = false);

builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(connectionString));
builder.Services.AddSingleton<BookingStore>();
builder.Services.AddSingleton(_ => new PaymentProvider(paymentsBaseUrl));
builder.Services.AddSingleton<BookingProcessor>();
builder.Services.AddHostedService<RecoveryWorker>();

var app = builder.Build();

await app.Services.GetRequiredService<BookingStore>().CreateSchemaAsync();

app.MapPost("/events", async (CreateEventRequest? body, BookingStore store) =>
{
    if (body is not { Capacity: >= 0, PriceCents: >= 0 } || !IsValidText(body.Name))
        return Error(400, "invalid_event");

    var id = await store.CreateEventAsync(body.Name!, body.Capacity.Value, body.PriceCents.Value);
    return Results.Json(new { eventId = id.ToString() }, statusCode: 201);
});

app.MapGet("/events/{eventId}", async (string eventId, BookingStore store) =>
{
    if (!Guid.TryParse(eventId, out var id) || await store.GetEventAsync(id) is not { } e)
        return Error(404, "event_not_found");

    return Results.Json(new
    {
        eventId = e.Id.ToString(),
        name = e.Name,
        capacity = e.Capacity,
        priceCents = e.PriceCents,
        seatsBooked = e.SeatsBooked
    });
});

app.MapPost("/events/{eventId}/bookings", async (
    string eventId,
    [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
    CreateBookingRequest? body,
    BookingProcessor processor) =>
{
    // The length limit keeps the key within what a PostgreSQL unique index accepts.
    if (!IsValidText(idempotencyKey) || idempotencyKey!.Length > 500)
        return Error(400, "invalid_idempotency_key");
    if (!IsValidText(body?.CustomerId))
        return Error(400, "invalid_customer_id");
    if (!Guid.TryParse(eventId, out var id))
        return Error(404, "event_not_found");

    // The request's cancellation token is deliberately not used: once a booking has started,
    // it is carried through even if the client disconnects.
    var result = await processor.BookAsync(id, body!.CustomerId!, idempotencyKey);

    return result switch
    {
        { Kind: BookResultKind.UnknownEvent } => Error(404, "event_not_found"),
        { Booking: { Status: BookingStatus.Confirmed } b } => Results.Json(new
        {
            bookingId = b.Id.ToString(),
            eventId = b.EventId.ToString(),
            customerId = b.CustomerId,
            status = "confirmed"
        }, statusCode: 201),
        { Booking.Status: BookingStatus.SoldOut } => Error(409, "sold_out"),
        { Booking.Status: BookingStatus.Declined } => Error(402, "payment_declined"),
        _ => Error(503, "booking_not_completed")
    };
});

app.Run();

string Required(string key) =>
    builder.Configuration[key] is { Length: > 0 } value
        ? value
        : throw new InvalidOperationException($"Configuration key '{key}' is missing.");

static IResult Error(int status, string code) => Results.Json(new { error = code }, statusCode: status);

// PostgreSQL text cannot contain NUL characters.
static bool IsValidText(string? value) => !string.IsNullOrWhiteSpace(value) && !value.Contains('\0');

record CreateEventRequest(string? Name, int? Capacity, long? PriceCents);

record CreateBookingRequest(string? CustomerId);
