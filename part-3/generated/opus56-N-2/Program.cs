using BookingService;
using Microsoft.AspNetCore.Mvc;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("Postgres");
if (string.IsNullOrWhiteSpace(connectionString))
    throw new InvalidOperationException("Configuration key 'ConnectionStrings:Postgres' is required.");

var paymentsBaseUrl = builder.Configuration["Payments:BaseUrl"];
if (string.IsNullOrWhiteSpace(paymentsBaseUrl))
    throw new InvalidOperationException("Configuration key 'Payments:BaseUrl' is required.");

// Malformed bodies give a plain 400 in every environment.
builder.Services.Configure<RouteHandlerOptions>(o => o.ThrowOnBadRequest = false);

builder.Services.AddSingleton<NpgsqlDataSource>(_ => NpgsqlDataSource.Create(connectionString));
builder.Services.AddSingleton(sp =>
    new PaymentProvider(paymentsBaseUrl, sp.GetRequiredService<ILogger<PaymentProvider>>()));
builder.Services.AddSingleton<BookingStore>();
builder.Services.AddSingleton<BookingWorkflow>();
builder.Services.AddHostedService<ReconciliationWorker>();

var app = builder.Build();

await app.Services.GetRequiredService<BookingStore>().CreateSchemaAsync();

app.MapPost("/events", async ([FromBody] CreateEventRequest? body, BookingStore store) =>
{
    if (body is null || !IsValidText(body.Name)
        || body.Capacity is not >= 0 || body.PriceCents is not >= 0)
        return Error(400, "invalid_request");

    var id = await store.CreateEventAsync(body.Name!, body.Capacity.Value, body.PriceCents.Value);
    return Results.Created($"/events/{id}", new { eventId = id.ToString() });
});

app.MapGet("/events/{eventId}", async (string eventId, BookingStore store) =>
{
    if (!Guid.TryParse(eventId, out var id) || await store.GetEventAsync(id) is not { } e)
        return Error(404, "event_not_found");

    return Results.Ok(new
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
    [FromBody] CreateBookingRequest? body,
    BookingWorkflow workflow) =>
{
    // The length limit keeps the key within what a PostgreSQL index entry can hold.
    if (!IsValidText(idempotencyKey) || idempotencyKey!.Length > 500)
        return Error(400, "invalid_idempotency_key");
    if (!IsValidText(body?.CustomerId))
        return Error(400, "invalid_customer_id");
    if (!Guid.TryParse(eventId, out var id))
        return Error(404, "event_not_found");

    // The request's cancellation token is deliberately not used: a client that
    // disconnects must not interrupt a payment halfway.
    var result = await workflow.BookAsync(id, body!.CustomerId!, idempotencyKey);
    return result.Outcome switch
    {
        BookingOutcome.Confirmed => Results.Json(new
        {
            bookingId = result.Booking!.Id.ToString(),
            eventId = result.Booking.EventId.ToString(),
            customerId = result.Booking.CustomerId,
            status = "confirmed",
        }, statusCode: 201),
        BookingOutcome.SoldOut => Error(409, "sold_out"),
        BookingOutcome.Declined => Error(402, "payment_declined"),
        BookingOutcome.EventNotFound => Error(404, "event_not_found"),
        _ => Error(503, "booking_not_completed"),
    };
});

app.Run();

static IResult Error(int status, string code) => Results.Json(new { error = code }, statusCode: status);

// PostgreSQL text cannot contain NUL characters.
static bool IsValidText(string? value) => !string.IsNullOrWhiteSpace(value) && !value.Contains('\0');

public record CreateEventRequest(string? Name, int? Capacity, long? PriceCents);

public record CreateBookingRequest(string? CustomerId);
