using System.Diagnostics.CodeAnalysis;
using BookingService;
using Microsoft.AspNetCore.Mvc;
using Npgsql;

const int MaxIdempotencyKeyLength = 512; // Keeps the key within PostgreSQL's index entry limit.

var builder = WebApplication.CreateBuilder(args);

var connectionString = Required("ConnectionStrings:Postgres");
var paymentsBaseUrl = new Uri(Required("Payments:BaseUrl").TrimEnd('/') + "/");

// Malformed bodies give a plain 400 in every environment.
builder.Services.Configure<RouteHandlerOptions>(o => o.ThrowOnBadRequest = false);

builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(connectionString));
builder.Services.AddHttpClient(PaymentClient.HttpClientName, client =>
{
    client.BaseAddress = paymentsBaseUrl;
    client.Timeout = PaymentClient.Timeout;
});
builder.Services.AddSingleton<PaymentClient>();
builder.Services.AddSingleton<Store>();
builder.Services.AddSingleton<BookingProcessor>();
builder.Services.AddHostedService<RecoveryWorker>();

var app = builder.Build();

await app.Services.GetRequiredService<Store>().CreateSchemaAsync();

app.MapPost("/events", async (CreateEventRequest? request, Store store) =>
{
    if (request is not { Name: { } name, Capacity: { } capacity, PriceCents: { } priceCents }
        || !IsValidText(name) || capacity < 0 || priceCents < 0)
    {
        return Error(400, "invalid_request");
    }

    var eventId = await store.CreateEventAsync(name, capacity, priceCents);
    return Results.Json(new { eventId = eventId.ToString() }, statusCode: 201);
});

app.MapGet("/events/{eventId}", async (string eventId, Store store) =>
{
    if (!Guid.TryParse(eventId, out var id) || await store.GetEventAsync(id) is not { } e)
    {
        return Error(404, "event_not_found");
    }

    return Results.Json(new
    {
        eventId = e.Id.ToString(),
        name = e.Name,
        capacity = e.Capacity,
        priceCents = e.PriceCents,
        seatsBooked = e.SeatsBooked,
    });
});

app.MapPost("/events/{eventId}/bookings", async (
    string eventId,
    [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
    CreateBookingRequest? request,
    BookingProcessor processor) =>
{
    if (!IsValidText(idempotencyKey) || idempotencyKey.Length > MaxIdempotencyKeyLength)
    {
        return Error(400, "invalid_idempotency_key");
    }

    if (!IsValidText(request?.CustomerId))
    {
        return Error(400, "invalid_customer_id");
    }

    // The request's abort token is deliberately not used: once started, a
    // booking is carried through even if the client disconnects.
    if (!Guid.TryParse(eventId, out var id)
        || await processor.BookAsync(id, request!.CustomerId!, idempotencyKey) is not { } booking)
    {
        return Error(404, "event_not_found");
    }

    return booking.Status switch
    {
        BookingStatus.Confirmed => Results.Json(new
        {
            bookingId = booking.Id.ToString(),
            eventId = booking.EventId.ToString(),
            customerId = booking.CustomerId,
            status = "confirmed",
        }, statusCode: 201),
        BookingStatus.SoldOut => Error(409, "sold_out"),
        BookingStatus.Declined => Error(402, "payment_declined"),
        _ => Error(503, "booking_not_completed"),
    };
});

app.Run();

string Required(string key) =>
    builder.Configuration[key] is { Length: > 0 } value
        ? value
        : throw new InvalidOperationException($"Configuration value '{key}' is missing.");

// PostgreSQL text cannot contain NUL characters.
static bool IsValidText([NotNullWhen(true)] string? value) => !string.IsNullOrWhiteSpace(value) && !value.Contains('\0');

static IResult Error(int statusCode, string error) => Results.Json(new { error }, statusCode: statusCode);

internal sealed record CreateEventRequest(string? Name, int? Capacity, long? PriceCents);

internal sealed record CreateBookingRequest(string? CustomerId);
