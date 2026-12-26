using BookingService;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("Postgres")
    ?? throw new InvalidOperationException("Configuration key 'ConnectionStrings:Postgres' is missing.");
var paymentsBaseUrl = builder.Configuration["Payments:BaseUrl"]
    ?? throw new InvalidOperationException("Configuration key 'Payments:BaseUrl' is missing.");

builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(connectionString));
builder.Services.AddHttpClient(PaymentClient.HttpClientName, client =>
{
    // The trailing slash keeps any path in the base URL when relative URLs are resolved.
    client.BaseAddress = new Uri(paymentsBaseUrl.TrimEnd('/') + "/");
    client.Timeout = PaymentClient.RequestTimeout;
});
builder.Services.AddSingleton<PaymentClient>();
builder.Services.AddSingleton<Store>();
builder.Services.AddSingleton<BookingProcessor>();
builder.Services.AddHostedService<PendingBookingWorker>();

// Malformed bodies give a plain 400 in every environment.
builder.Services.Configure<RouteHandlerOptions>(options => options.ThrowOnBadRequest = false);

var app = builder.Build();

await app.Services.GetRequiredService<Store>().CreateSchemaAsync();

app.MapPost("/events", async (CreateEventRequest? request, Store store) =>
{
    if (request is null || !IsValidText(request.Name)
        || request.Capacity is not >= 0 || request.PriceCents is not >= 0)
    {
        return Error(400, "invalid_request");
    }

    var eventId = await store.CreateEventAsync(request.Name!, request.Capacity.Value, request.PriceCents.Value);
    return Results.Json(new { eventId }, statusCode: 201);
});

app.MapGet("/events/{eventId}", async (string eventId, Store store) =>
{
    var found = Guid.TryParse(eventId, out var id) ? await store.GetEventAsync(id) : null;
    return found is null ? Error(404, "event_not_found") : Results.Json(found);
});

app.MapPost("/events/{eventId}/bookings", async (
    string eventId, CreateBookingRequest? request, HttpRequest http, BookingProcessor processor) =>
{
    var key = http.Headers["Idempotency-Key"].ToString();
    // The upper bound keeps the key within what a PostgreSQL index entry can hold.
    if (string.IsNullOrWhiteSpace(key) || key.Length > 500)
    {
        return Error(400, "invalid_idempotency_key");
    }
    if (!IsValidText(request?.CustomerId))
    {
        return Error(400, "invalid_customer_id");
    }
    if (!Guid.TryParse(eventId, out var id))
    {
        return Error(404, "event_not_found");
    }

    // The request's abort token is deliberately not used: a client that disconnects
    // must not interrupt a payment that is under way.
    var booking = await processor.BookAsync(id, key, request!.CustomerId!);
    if (booking is null)
    {
        return Error(404, "event_not_found");
    }

    return booking.Status switch
    {
        BookingStatus.Confirmed => Results.Json(
            new
            {
                bookingId = booking.Id,
                eventId = booking.EventId,
                customerId = booking.CustomerId,
                status = "confirmed"
            },
            statusCode: 201),
        BookingStatus.SoldOut => Error(409, "sold_out"),
        BookingStatus.Declined => Error(402, "payment_declined"),
        _ => Error(503, "booking_incomplete")
    };
});

app.Run();

static IResult Error(int statusCode, string error) => Results.Json(new { error }, statusCode: statusCode);

// PostgreSQL text cannot contain NUL characters.
static bool IsValidText(string? value) => !string.IsNullOrWhiteSpace(value) && !value.Contains('\0');

record CreateEventRequest(string? Name, int? Capacity, long? PriceCents);

record CreateBookingRequest(string? CustomerId);
