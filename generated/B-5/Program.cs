using BookingService;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("Postgres")
    ?? throw new InvalidOperationException("ConnectionStrings:Postgres is not configured.");
var paymentsBaseUrl = builder.Configuration["Payments:BaseUrl"]
    ?? throw new InvalidOperationException("Payments:BaseUrl is not configured.");

builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(connectionString));
builder.Services.AddSingleton(services => new PaymentClient(
    new Uri(paymentsBaseUrl.TrimEnd('/') + "/"),
    services.GetRequiredService<ILogger<PaymentClient>>()));
builder.Services.AddSingleton<BookingStore>();
builder.Services.AddSingleton<BookingProcessor>();
builder.Services.AddHostedService<PendingBookingWorker>();

var app = builder.Build();

await app.Services.GetRequiredService<BookingStore>().CreateSchemaAsync();

app.MapPost("/events", async (CreateEventRequest body, BookingStore store) =>
{
    if (!Input.IsValid(body.Name, maxLength: 1000)
        || body.Capacity is not >= 0
        || body.PriceCents is not >= 0)
    {
        return Results.BadRequest(new { error = "invalid_request" });
    }

    var id = await store.CreateEventAsync(body.Name!, body.Capacity.Value, body.PriceCents.Value);
    return Results.Json(new { eventId = id.ToString() }, statusCode: StatusCodes.Status201Created);
});

app.MapGet("/events/{eventId}", async (string eventId, BookingStore store) =>
{
    if (!Guid.TryParse(eventId, out var id) || await store.FindEventAsync(id) is not { } found)
    {
        return Results.NotFound(new { error = "not_found" });
    }

    return Results.Ok(new
    {
        eventId = found.Id.ToString(),
        name = found.Name,
        capacity = found.Capacity,
        priceCents = found.PriceCents,
        seatsBooked = found.SeatsBooked,
    });
});

// No request cancellation token is passed on purpose: once started, a booking is
// finished and saved even if the caller disconnects.
app.MapPost("/events/{eventId}/bookings",
    async (string eventId, HttpRequest request, CreateBookingRequest body, BookingProcessor processor) =>
    {
        var idempotencyKey = request.Headers["Idempotency-Key"].ToString();
        if (!Input.IsValid(idempotencyKey, maxLength: 500) || !Input.IsValid(body.CustomerId, maxLength: 500))
        {
            return Results.BadRequest(new { error = "invalid_request" });
        }

        Guid? id = Guid.TryParse(eventId, out var parsed) ? parsed : null;
        var booking = await processor.BookAsync(id, idempotencyKey, body.CustomerId!);

        return booking.Status switch
        {
            BookingStatus.Confirmed => Results.Json(
                new
                {
                    bookingId = booking.Id.ToString(),
                    eventId = booking.EventId!.Value.ToString(),
                    customerId = booking.CustomerId,
                    status = "confirmed",
                },
                statusCode: StatusCodes.Status201Created),
            BookingStatus.SoldOut => Results.Json(
                new { error = "sold_out" }, statusCode: StatusCodes.Status409Conflict),
            BookingStatus.Declined => Results.Json(
                new { error = "payment_declined" }, statusCode: StatusCodes.Status402PaymentRequired),
            BookingStatus.NotFound => Results.NotFound(new { error = "not_found" }),
            // Still pending: the outcome of the payment is not known yet.
            _ => Results.Json(
                new { error = "payment_unavailable" }, statusCode: StatusCodes.Status503ServiceUnavailable),
        };
    });

app.Run();

internal sealed record CreateEventRequest(string? Name, int? Capacity, long? PriceCents);

internal sealed record CreateBookingRequest(string? CustomerId);

internal static class Input
{
    // PostgreSQL text cannot hold NUL characters.
    public static bool IsValid(string? value, int maxLength) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= maxLength && !value.Contains('\0');
}
