using BookingService.Api;
using BookingService.Bookings;
using BookingService.Data;
using BookingService.Payments;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("Postgres")
    ?? throw new InvalidOperationException("Configuration key 'ConnectionStrings:Postgres' is missing.");
var paymentsBaseUrl = builder.Configuration["Payments:BaseUrl"]
    ?? throw new InvalidOperationException("Configuration key 'Payments:BaseUrl' is missing.");

var dataSource = NpgsqlDataSource.Create(connectionString);
builder.Services.AddSingleton(dataSource);
builder.Services.AddSingleton<EventStore>();
builder.Services.AddSingleton<BookingCoordinator>();
builder.Services.AddHttpClient<PaymentClient>(client =>
{
    client.BaseAddress = new Uri(paymentsBaseUrl.TrimEnd('/') + "/");
    client.Timeout = TimeSpan.FromSeconds(10);
});
builder.Services.AddHostedService<BookingSweeper>();

var app = builder.Build();

await Schema.EnsureCreatedAsync(dataSource, CancellationToken.None);

app.MapPost("/events", async (CreateEventRequest? request, EventStore events) =>
{
    if (request is null
        || string.IsNullOrWhiteSpace(request.Name)
        || request.Capacity is null or <= 0
        || request.PriceCents is null or < 0)
    {
        return Results.BadRequest(new { error = "invalid_event" });
    }

    var eventId = await events.CreateAsync(request.Name, request.Capacity.Value, request.PriceCents.Value, CancellationToken.None);
    return Results.Json(new { eventId = eventId.ToString("D") }, statusCode: 201);
});

app.MapGet("/events/{eventId}", async (string eventId, EventStore events) =>
{
    if (!Guid.TryParse(eventId, out var id))
        return Results.NotFound(new { error = "event_not_found" });

    var view = await events.GetAsync(id, CancellationToken.None);
    return view is null
        ? Results.NotFound(new { error = "event_not_found" })
        : Results.Json(view);
});

app.MapPost("/events/{eventId}/bookings", async (string eventId, HttpRequest http, CreateBookingRequest? request, BookingCoordinator bookings) =>
{
    var idempotencyKey = http.Headers["Idempotency-Key"].ToString();
    if (string.IsNullOrWhiteSpace(idempotencyKey) || idempotencyKey.Length > 255)
        return Results.BadRequest(new { error = "idempotency_key_required" });

    var customerId = request?.CustomerId;
    if (string.IsNullOrWhiteSpace(customerId))
        return Results.BadRequest(new { error = "customer_id_required" });

    if (!Guid.TryParse(eventId, out var id))
        return Results.NotFound(new { error = "event_not_found" });

    var result = await bookings.CreateAsync(id, customerId, idempotencyKey, CancellationToken.None);

    return result.Outcome switch
    {
        BookingOutcome.Confirmed => Confirmed(result.Booking!),
        BookingOutcome.SoldOut => Results.Json(new { error = "sold_out" }, statusCode: 409),
        BookingOutcome.PaymentDeclined => Results.Json(new { error = "payment_declined" }, statusCode: 402),
        BookingOutcome.EventNotFound => Results.NotFound(new { error = "event_not_found" }),
        BookingOutcome.KeyMismatch => Results.BadRequest(new { error = "idempotency_key_mismatch" }),
        _ => Unavailable(http),
    };
});

app.Run();

static IResult Confirmed(BookingRecord booking) => Results.Json(new
{
    bookingId = booking.BookingId.ToString("D"),
    eventId = booking.EventId.ToString("D"),
    customerId = booking.CustomerId,
    status = "confirmed",
}, statusCode: 201);

static IResult Unavailable(HttpRequest http)
{
    http.HttpContext.Response.Headers["Retry-After"] = "5";
    return Results.Json(new { error = "booking_not_completed" }, statusCode: 503);
}
