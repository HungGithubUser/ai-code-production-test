using BookingService;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("Postgres")
    ?? throw new InvalidOperationException("ConnectionStrings:Postgres is not configured.");
var paymentsBaseUrl = builder.Configuration["Payments:BaseUrl"]
    ?? throw new InvalidOperationException("Payments:BaseUrl is not configured.");

builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(connectionString));
builder.Services.AddHttpClient(PaymentClient.Name, client =>
{
    client.BaseAddress = new Uri(paymentsBaseUrl.TrimEnd('/') + "/");
    client.Timeout = PaymentClient.Timeout;
});
builder.Services.AddSingleton<PaymentClient>();
builder.Services.AddSingleton<Store>();
builder.Services.AddSingleton<Bookings>();
builder.Services.AddHostedService<Reconciler>();

var app = builder.Build();

await app.Services.GetRequiredService<Store>().CreateSchemaAsync();

app.MapPost("/events", async (CreateEventRequest request, Store store) =>
{
    if (string.IsNullOrWhiteSpace(request.Name) || request.Capacity is not >= 0 || request.PriceCents is not >= 0)
        return Error(StatusCodes.Status400BadRequest, "invalid_request");

    var eventId = await store.CreateEventAsync(request.Name, request.Capacity.Value, request.PriceCents.Value);
    return Results.Json(new { eventId }, statusCode: StatusCodes.Status201Created);
});

app.MapGet("/events/{eventId}", async (string eventId, Store store) =>
{
    var found = Guid.TryParse(eventId, out var id) ? await store.FindEventAsync(id) : null;
    return found is null ? Error(StatusCodes.Status404NotFound, "not_found") : Results.Ok(found);
});

app.MapPost("/events/{eventId}/bookings", async (
    string eventId, BookingRequest? request, HttpContext context, Bookings bookings) =>
{
    var key = context.Request.Headers["Idempotency-Key"].ToString();
    var customerId = request?.CustomerId;
    if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(customerId))
        return Error(StatusCodes.Status400BadRequest, "invalid_request");

    Guid? id = Guid.TryParse(eventId, out var parsed) ? parsed : null;
    var booking = await bookings.BookAsync(id, key, customerId, context.RequestAborted);

    return booking?.Status switch
    {
        null => Error(StatusCodes.Status404NotFound, "not_found"),
        BookingStatus.Confirmed => Results.Json(
            new { bookingId = booking.Id, eventId = booking.EventId, customerId = booking.CustomerId, status = booking.Status },
            statusCode: StatusCodes.Status201Created),
        BookingStatus.SoldOut => Error(StatusCodes.Status409Conflict, "sold_out"),
        BookingStatus.Declined => Error(StatusCodes.Status402PaymentRequired, "payment_declined"),
        // Still pending: the outcome is not known yet. The client retries with the same key.
        _ => Error(StatusCodes.Status503ServiceUnavailable, "booking_incomplete"),
    };
});

app.Run();

static IResult Error(int statusCode, string error) => Results.Json(new { error }, statusCode: statusCode);

record CreateEventRequest(string? Name, int? Capacity, long? PriceCents);

record BookingRequest(string? CustomerId);
