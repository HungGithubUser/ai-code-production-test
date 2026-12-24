using BookingService;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("Postgres")
    ?? throw new InvalidOperationException("ConnectionStrings:Postgres is not configured.");
var paymentsUrl = builder.Configuration["Payments:BaseUrl"]
    ?? throw new InvalidOperationException("Payments:BaseUrl is not configured.");

builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(connectionString));
builder.Services.AddSingleton<Store>();
builder.Services.AddHttpClient<PaymentClient>(client =>
{
    // The trailing slash keeps any path in the base URL when relative URLs are resolved.
    client.BaseAddress = new Uri(paymentsUrl.TrimEnd('/') + "/");
    // Must stay well below Store.LeaseSeconds.
    client.Timeout = TimeSpan.FromSeconds(10);
});
builder.Services.AddTransient<BookingProcessor>();
builder.Services.AddHostedService<Reconciler>();

var app = builder.Build();

await app.Services.GetRequiredService<Store>().InitializeAsync();

app.MapPost("/events", async (CreateEventRequest request, Store store) =>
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

app.MapGet("/events/{eventId}", async (string eventId, Store store) =>
{
    var view = Guid.TryParse(eventId, out var id) ? await store.GetEventAsync(id) : null;
    return view is null ? Error(StatusCodes.Status404NotFound, "not_found") : Results.Json(view);
});

app.MapPost("/events/{eventId}/bookings", async (
    string eventId,
    CreateBookingRequest request,
    HttpRequest http,
    Store store,
    BookingProcessor processor) =>
{
    var key = http.Headers["Idempotency-Key"].ToString();
    if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(request.CustomerId))
    {
        return Error(StatusCodes.Status400BadRequest, "invalid_request");
    }

    // A key that was used before always maps to the booking made by its first request.
    var booking = await store.FindByKeyAsync(key);
    if (booking is null)
    {
        if (Guid.TryParse(eventId, out var id))
        {
            booking = await store.ReserveAsync(id, key, request.CustomerId);
        }

        if (booking is null)
        {
            return Error(StatusCodes.Status404NotFound, "not_found");
        }
    }

    // Deliberately not tied to the request: a client that disconnects must not abort a payment halfway.
    booking = await processor.CompleteAsync(booking.Id, wait: TimeSpan.FromSeconds(12));

    return booking.Status switch
    {
        BookingStatus.Confirmed => Results.Json(
            new
            {
                bookingId = booking.Id.ToString(),
                eventId = booking.EventId.ToString(),
                customerId = booking.CustomerId,
                status = BookingStatus.Confirmed,
            },
            statusCode: StatusCodes.Status201Created),
        BookingStatus.SoldOut => Error(StatusCodes.Status409Conflict, "sold_out"),
        BookingStatus.Declined => Error(StatusCodes.Status402PaymentRequired, "payment_declined"),
        _ => Error(StatusCodes.Status503ServiceUnavailable, "booking_pending"),
    };
});

app.Run();

static IResult Error(int statusCode, string error) => Results.Json(new { error }, statusCode: statusCode);

record CreateEventRequest(string? Name, int? Capacity, long? PriceCents);

record CreateBookingRequest(string? CustomerId);
