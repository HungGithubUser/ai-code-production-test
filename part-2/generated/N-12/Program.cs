using BookingService;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("Postgres")
    ?? throw new InvalidOperationException("Configuration key ConnectionStrings:Postgres is missing.");
var paymentsBaseUrl = builder.Configuration["Payments:BaseUrl"]
    ?? throw new InvalidOperationException("Configuration key Payments:BaseUrl is missing.");

builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(connectionString));
builder.Services.AddSingleton(services => new PaymentClient(
    paymentsBaseUrl, services.GetRequiredService<ILogger<PaymentClient>>()));
builder.Services.AddSingleton<BookingStore>();
builder.Services.AddSingleton<BookingProcessor>();
builder.Services.AddHostedService<PendingBookingRecovery>();

var app = builder.Build();

await app.Services.GetRequiredService<BookingStore>().CreateSchemaAsync();

app.MapPost("/events", async (CreateEventRequest request, BookingStore store) =>
{
    if (!IsValidText(request.Name) || request.Capacity is not >= 0 || request.PriceCents is not >= 0)
    {
        return Error(StatusCodes.Status400BadRequest, "invalid_request");
    }

    var id = await store.CreateEventAsync(request.Name!, request.Capacity.Value, request.PriceCents.Value);
    return Results.Created($"/events/{id}", new { eventId = id.ToString() });
});

app.MapGet("/events/{eventId}", async (string eventId, BookingStore store) =>
{
    var found = Guid.TryParse(eventId, out var id) ? await store.FindEventAsync(id) : null;
    return found is null
        ? Error(StatusCodes.Status404NotFound, "event_not_found")
        : Results.Ok(new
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
    BookingRequest request,
    HttpContext context,
    BookingProcessor processor) =>
{
    var key = context.Request.Headers["Idempotency-Key"].ToString();

    // The length limit keeps the key within what a PostgreSQL index can hold.
    if (!IsValidText(key) || key.Length > 500 || !IsValidText(request.CustomerId))
    {
        return Error(StatusCodes.Status400BadRequest, "invalid_request");
    }

    Guid? parsedEventId = Guid.TryParse(eventId, out var id) ? id : null;
    var booking = await processor.BookAsync(key, parsedEventId, request.CustomerId!, context.RequestAborted);

    return booking.Status switch
    {
        BookingStatus.Confirmed => Results.Json(
            new
            {
                bookingId = booking.Id.ToString(),
                eventId = booking.EventId!.Value.ToString(),
                customerId = booking.CustomerId,
                status = "confirmed"
            },
            statusCode: StatusCodes.Status201Created),
        BookingStatus.SoldOut => Error(StatusCodes.Status409Conflict, "sold_out"),
        BookingStatus.Declined => Error(StatusCodes.Status402PaymentRequired, "payment_declined"),
        BookingStatus.EventNotFound => Error(StatusCodes.Status404NotFound, "event_not_found"),
        _ => Error(StatusCodes.Status503ServiceUnavailable, "booking_not_completed")
    };
});

app.Run();

static IResult Error(int statusCode, string error) => Results.Json(new { error }, statusCode: statusCode);

// PostgreSQL text cannot contain the NUL character.
static bool IsValidText(string? value) => !string.IsNullOrWhiteSpace(value) && !value.Contains('\0');

record CreateEventRequest(string? Name, int? Capacity, long? PriceCents);

record BookingRequest(string? CustomerId);
