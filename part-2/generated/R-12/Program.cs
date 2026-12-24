using BookingService;
using Microsoft.AspNetCore.Mvc;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("Postgres")
    ?? throw new InvalidOperationException("ConnectionStrings:Postgres is not configured.");
var paymentsUrl = builder.Configuration["Payments:BaseUrl"]
    ?? throw new InvalidOperationException("Payments:BaseUrl is not configured.");

builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(connectionString));
builder.Services.AddHttpClient(PaymentClient.Name, client =>
{
    // The trailing slash keeps any path prefix in the configured base URL.
    client.BaseAddress = new Uri(paymentsUrl.TrimEnd('/') + "/");
    client.Timeout = TimeSpan.FromSeconds(10);
});
builder.Services.AddSingleton<PaymentClient>();
builder.Services.AddSingleton<Database>();
builder.Services.AddSingleton<BookingProcessor>();
builder.Services.AddHostedService<Reconciler>();

var app = builder.Build();

await app.Services.GetRequiredService<Database>().InitializeAsync();

app.MapPost("/events", async (CreateEventRequest? request, Database database) =>
{
    if (request is null
        || !IsValidText(request.Name)
        || request.Capacity is not >= 0
        || request.PriceCents is not >= 0)
    {
        return Error(400, "invalid_request");
    }

    var eventId = await database.CreateEventAsync(request.Name!, request.Capacity.Value, request.PriceCents.Value);
    return Results.Json(new { eventId }, statusCode: 201);
});

app.MapGet("/events/{eventId}", async (string eventId, Database database) =>
{
    var view = IsValidText(eventId) ? await database.GetEventAsync(eventId) : null;
    return view is null ? Error(404, "event_not_found") : Results.Json(view);
});

app.MapPost("/events/{eventId}/bookings", async (
    string eventId,
    [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
    CreateBookingRequest? request,
    BookingProcessor processor,
    CancellationToken cancellationToken) =>
{
    if (!IsValidText(idempotencyKey) || !IsValidText(request?.CustomerId))
    {
        return Error(400, "invalid_request");
    }
    if (!IsValidText(eventId))
    {
        return Error(404, "event_not_found");
    }

    var booking = await processor.BookAsync(idempotencyKey!, eventId, request!.CustomerId!, cancellationToken);

    return booking?.State switch
    {
        BookingState.Confirmed => Results.Json(
            new
            {
                bookingId = booking.Id,
                eventId = booking.EventId,
                customerId = booking.CustomerId,
                status = "confirmed",
            },
            statusCode: 201),
        BookingState.SoldOut => Error(409, "sold_out"),
        BookingState.Declined => Error(402, "payment_declined"),
        BookingState.EventNotFound => Error(404, "event_not_found"),
        // Not decided yet: the client repeats the request with the same key.
        _ => Error(503, "booking_not_completed"),
    };
});

app.Run();

static IResult Error(int status, string error) => Results.Json(new { error }, statusCode: status);

// PostgreSQL text cannot hold NUL characters.
static bool IsValidText(string? value) => !string.IsNullOrWhiteSpace(value) && !value.Contains('\0');

record CreateEventRequest(string? Name, int? Capacity, long? PriceCents);

record CreateBookingRequest(string? CustomerId);
