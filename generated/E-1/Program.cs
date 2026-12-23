using BookingService;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

string Required(string key) =>
    builder.Configuration[key] is { Length: > 0 } value
        ? value
        : throw new InvalidOperationException($"Configuration key '{key}' is required.");

var connectionString = Required("ConnectionStrings:Postgres");
var paymentsBaseUrl = Required("Payments:BaseUrl");

builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(connectionString));
builder.Services.AddSingleton(services =>
    new PaymentClient(paymentsBaseUrl, services.GetRequiredService<ILogger<PaymentClient>>()));
builder.Services.AddSingleton<BookingStore>();
builder.Services.AddSingleton<BookingProcessor>();
builder.Services.AddHostedService<Reconciler>();

var app = builder.Build();

await Database.InitializeAsync(app.Services.GetRequiredService<NpgsqlDataSource>());

app.MapPost("/events", async (CreateEventRequest? body, BookingStore store) =>
{
    if (body is not { Name: { } name, Capacity: { } capacity, PriceCents: { } price }
        || !IsValidText(name, int.MaxValue) || capacity < 0 || price < 0)
    {
        return Error(400, "invalid_request");
    }

    var id = await store.CreateEventAsync(name, capacity, price);
    return Results.Json(new { eventId = id.ToString() }, statusCode: 201);
});

app.MapGet("/events/{eventId}", async (string eventId, BookingStore store) =>
{
    if (!Guid.TryParse(eventId, out var id) || await store.GetEventAsync(id) is not { } found)
    {
        return Error(404, "not_found");
    }

    return Results.Ok(new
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
    CreateBookingRequest? body,
    HttpRequest request,
    BookingStore store,
    BookingProcessor processor) =>
{
    var key = request.Headers["Idempotency-Key"].ToString();
    if (!IsValidText(key, 512) || body?.CustomerId is not { } customerId || !IsValidText(customerId, 512))
    {
        return Error(400, "invalid_request");
    }

    if (!Guid.TryParse(eventId, out var id) || await store.GetEventAsync(id) is null)
    {
        return Error(404, "not_found");
    }

    var bookingId = await store.ReserveAsync(id, customerId, key);
    var booking = await processor.CompleteAsync(bookingId);

    return booking.Status switch
    {
        BookingStatus.Confirmed => Results.Json(new
        {
            bookingId = booking.Id.ToString(),
            eventId = booking.EventId.ToString(),
            customerId = booking.CustomerId,
            status = booking.Status
        }, statusCode: 201),
        BookingStatus.SoldOut => Error(409, "sold_out"),
        BookingStatus.Declined => Error(402, "payment_declined"),
        BookingStatus.Expired => Error(503, "booking_failed"),
        // Outcome unknown: retrying with the same Idempotency-Key is safe and resumes this booking.
        _ => Error(503, "booking_pending")
    };
});

app.Run();

static IResult Error(int status, string code) => Results.Json(new { error = code }, statusCode: status);

// PostgreSQL text cannot contain NUL; the length limit keeps the unique index within its size limit.
static bool IsValidText(string value, int maxLength) =>
    !string.IsNullOrWhiteSpace(value) && value.Length <= maxLength && !value.Contains('\0');

internal sealed record CreateEventRequest(string? Name, int? Capacity, long? PriceCents);

internal sealed record CreateBookingRequest(string? CustomerId);
