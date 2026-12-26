using BookingService;
using Microsoft.AspNetCore.Mvc;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("Postgres");
if (string.IsNullOrWhiteSpace(connectionString))
    throw new InvalidOperationException("ConnectionStrings:Postgres is not configured.");

var paymentsBaseUrl = builder.Configuration["Payments:BaseUrl"];
if (string.IsNullOrWhiteSpace(paymentsBaseUrl))
    throw new InvalidOperationException("Payments:BaseUrl is not configured.");

builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(connectionString));
builder.Services.AddHttpClient(PaymentClient.HttpClientName, client =>
{
    // The trailing slash keeps a path in the base URL when relative URLs are resolved.
    client.BaseAddress = new Uri(paymentsBaseUrl.TrimEnd('/') + "/");
    client.Timeout = PaymentClient.Timeout;
});
builder.Services.AddSingleton<PaymentClient>();
builder.Services.AddSingleton<BookingStore>();
builder.Services.AddSingleton<BookingProcessor>();
builder.Services.AddHostedService<RecoveryWorker>();

// Malformed bodies give a plain 400 in every environment.
builder.Services.Configure<RouteHandlerOptions>(o => o.ThrowOnBadRequest = false);

var app = builder.Build();

await app.Services.GetRequiredService<BookingStore>().CreateSchemaAsync();

app.MapPost("/events", async (CreateEventRequest? body, BookingStore store, CancellationToken ct) =>
{
    if (body is null || !IsValidText(body.Name))
        return Error(400, "name_required");
    if (body.Capacity is not >= 0)
        return Error(400, "invalid_capacity");
    if (body.PriceCents is not >= 0)
        return Error(400, "invalid_price");

    var eventId = await store.CreateEventAsync(body.Name!, body.Capacity.Value, body.PriceCents.Value, ct);
    return Results.Json(new { eventId = eventId.ToString() }, statusCode: 201);
});

app.MapGet("/events/{eventId}", async (string eventId, BookingStore store, CancellationToken ct) =>
{
    var found = Guid.TryParseExact(eventId, "D", out var id) ? await store.GetEventAsync(id, ct) : null;
    return found is null
        ? Error(404, "event_not_found")
        : Results.Json(new
        {
            eventId = found.Id.ToString(),
            name = found.Name,
            capacity = found.Capacity,
            priceCents = found.PriceCents,
            seatsBooked = found.SeatsBooked
        });
});

app.MapPost("/events/{eventId}/bookings", async (
    string eventId,
    [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
    CreateBookingRequest? body,
    BookingProcessor processor,
    CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(idempotencyKey))
        return Error(400, "idempotency_key_required");
    if (idempotencyKey.Length > 500) // must fit in a PostgreSQL index entry
        return Error(400, "idempotency_key_too_long");
    if (body is null || !IsValidText(body.CustomerId))
        return Error(400, "customer_id_required");
    if (!Guid.TryParseExact(eventId, "D", out var id))
        return Error(404, "event_not_found");

    var booking = await processor.BookAsync(id, idempotencyKey, body.CustomerId!, ct);
    return booking?.Status switch
    {
        null => Error(404, "event_not_found"),
        BookingStatus.Confirmed => Results.Json(new
        {
            bookingId = booking.Id.ToString(),
            eventId = booking.EventId.ToString(),
            customerId = booking.CustomerId,
            status = "confirmed"
        }, statusCode: 201),
        BookingStatus.SoldOut => Error(409, "sold_out"),
        BookingStatus.Declined => Error(402, "payment_declined"),
        _ => Error(503, "booking_not_completed")
    };
});

app.Run();

static IResult Error(int statusCode, string error) => Results.Json(new { error }, statusCode: statusCode);

// PostgreSQL text cannot contain NUL characters.
static bool IsValidText(string? value) => !string.IsNullOrWhiteSpace(value) && !value.Contains('\0');

internal sealed record CreateEventRequest(string? Name, int? Capacity, long? PriceCents);

internal sealed record CreateBookingRequest(string? CustomerId);
