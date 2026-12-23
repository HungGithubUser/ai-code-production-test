using BookingService;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

string Required(string key) =>
    builder.Configuration[key] ?? throw new InvalidOperationException($"Configuration key '{key}' is missing.");

var connectionString = Required("ConnectionStrings:Postgres");
var paymentsUrl = new Uri(Required("Payments:BaseUrl").TrimEnd('/') + "/");

builder.Services.AddSingleton(NpgsqlDataSource.Create(connectionString));
builder.Services.AddHttpClient(PaymentClient.ClientName, client =>
{
    client.BaseAddress = paymentsUrl;
    client.Timeout = PaymentClient.Timeout;
});
builder.Services.AddSingleton<BookingStore>();
builder.Services.AddSingleton<PaymentClient>();
builder.Services.AddSingleton<BookingProcessor>();
builder.Services.AddHostedService<Reconciler>();

var app = builder.Build();

await app.Services.GetRequiredService<BookingStore>().InitializeAsync();

app.MapPost("/events", async (CreateEventRequest request, BookingStore store) =>
{
    if (string.IsNullOrWhiteSpace(request.Name) || request.Name.Contains('\0')
        || request.Capacity is not >= 0 || request.PriceCents is not > 0)
    {
        return Error(StatusCodes.Status400BadRequest, "invalid_event");
    }

    var id = await store.CreateEventAsync(request.Name, request.Capacity.Value, request.PriceCents.Value);
    return Results.Json(new { eventId = id }, statusCode: StatusCodes.Status201Created);
});

app.MapGet("/events/{eventId}", async (string eventId, BookingStore store) =>
    await store.FindEventAsync(eventId) is { } found
        ? Results.Ok(new
        {
            eventId = found.Id,
            name = found.Name,
            capacity = found.Capacity,
            priceCents = found.PriceCents,
            seatsBooked = found.SeatsBooked
        })
        : Results.NotFound());

app.MapPost("/events/{eventId}/bookings", async (
    string eventId, BookingRequest? request, HttpContext context, BookingProcessor processor) =>
{
    var key = context.Request.Headers["Idempotency-Key"].ToString();
    var customerId = request?.CustomerId;
    if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(customerId) || customerId.Contains('\0'))
        return Error(StatusCodes.Status400BadRequest, "invalid_request");

    var booking = await processor.BookAsync(key, eventId, customerId, context.RequestAborted);
    return booking.Status switch
    {
        BookingStatus.Confirmed => Results.Json(
            new { bookingId = booking.Id, eventId = booking.EventId, customerId = booking.CustomerId, status = "confirmed" },
            statusCode: StatusCodes.Status201Created),
        BookingStatus.SoldOut => Error(StatusCodes.Status409Conflict, "sold_out"),
        BookingStatus.Declined => Error(StatusCodes.Status402PaymentRequired, "payment_declined"),
        BookingStatus.UnknownEvent => Results.NotFound(),
        _ => Error(StatusCodes.Status503ServiceUnavailable, "booking_incomplete")
    };
});

app.Run();

static IResult Error(int statusCode, string error) => Results.Json(new { error }, statusCode: statusCode);

record CreateEventRequest(string? Name, int? Capacity, long? PriceCents);

record BookingRequest(string? CustomerId);
