using BookingService;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

string Required(string key) =>
    builder.Configuration[key] is { Length: > 0 } value
        ? value
        : throw new InvalidOperationException($"Configuration key '{key}' is missing.");

var connectionString = Required("ConnectionStrings:Postgres");
var paymentsUrl = new Uri(Required("Payments:BaseUrl").TrimEnd('/') + "/");

builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(connectionString));
builder.Services.AddSingleton<BookingStore>();
builder.Services.AddHttpClient<PaymentClient>(client =>
{
    client.BaseAddress = paymentsUrl;
    client.Timeout = TimeSpan.FromSeconds(10);
});
builder.Services.AddTransient<BookingProcessor>();
builder.Services.AddHostedService<PendingBookingReconciler>();

var app = builder.Build();

await app.Services.GetRequiredService<BookingStore>().InitializeAsync();

app.MapPost("/events", async (CreateEventRequest request, BookingStore store) =>
{
    if (string.IsNullOrWhiteSpace(request.Name)
        || request.Capacity is not >= 0
        || request.PriceCents is not >= 0)
    {
        return Error(StatusCodes.Status400BadRequest, "invalid_request");
    }

    var id = await store.CreateEventAsync(request.Name, request.Capacity.Value, request.PriceCents.Value);
    return Results.Json(new { eventId = id.ToString() }, statusCode: StatusCodes.Status201Created);
});

app.MapGet("/events/{eventId}", async (string eventId, BookingStore store) =>
    Guid.TryParse(eventId, out var id) && await store.GetEventAsync(id) is { } found
        ? Results.Ok(found)
        : Error(StatusCodes.Status404NotFound, "event_not_found"));

app.MapPost("/events/{eventId}/bookings", async (
    string eventId,
    BookingRequest request,
    HttpRequest http,
    BookingStore store,
    BookingProcessor processor) =>
{
    var key = http.Headers["Idempotency-Key"].ToString();
    if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(request.CustomerId))
    {
        return Error(StatusCodes.Status400BadRequest, "invalid_request");
    }

    // A known key is answered from its first request, whatever this request says.
    var booking = await store.FindByKeyAsync(key);
    if (booking is null && Guid.TryParse(eventId, out var id))
    {
        booking = await store.ReserveAsync(id, request.CustomerId, key);
    }

    if (booking is null)
    {
        return Error(StatusCodes.Status404NotFound, "event_not_found");
    }

    booking = await processor.CompleteAsync(booking);

    return booking.Status switch
    {
        BookingStatus.Confirmed => Results.Json(new
        {
            bookingId = booking.Id.ToString(),
            eventId = booking.EventId.ToString(),
            customerId = booking.CustomerId,
            status = BookingStatus.Confirmed
        }, statusCode: StatusCodes.Status201Created),
        BookingStatus.Declined => Error(StatusCodes.Status402PaymentRequired, "payment_declined"),
        BookingStatus.SoldOut => Error(StatusCodes.Status409Conflict, "sold_out"),
        _ => Error(StatusCodes.Status503ServiceUnavailable, "booking_incomplete")
    };
});

app.Run();

static IResult Error(int status, string code) => Results.Json(new { error = code }, statusCode: status);

internal sealed record CreateEventRequest(string? Name, int? Capacity, long? PriceCents);

internal sealed record BookingRequest(string? CustomerId);
