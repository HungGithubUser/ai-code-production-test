using BookingService;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("Postgres")
    ?? throw new InvalidOperationException("ConnectionStrings:Postgres is not configured.");
var paymentsUrl = builder.Configuration["Payments:BaseUrl"]
    ?? throw new InvalidOperationException("Payments:BaseUrl is not configured.");

builder.Services.AddSingleton(NpgsqlDataSource.Create(connectionString));
builder.Services.AddHttpClient<PaymentClient>(client =>
{
    client.BaseAddress = new Uri(paymentsUrl.TrimEnd('/') + "/");
    client.Timeout = TimeSpan.FromSeconds(10);
})
// The reconciler holds on to its client, so connections are recycled here to pick up DNS changes.
.ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(2) })
.SetHandlerLifetime(Timeout.InfiniteTimeSpan);
builder.Services.AddTransient<BookingStore>();
builder.Services.AddTransient<BookingProcessor>();
builder.Services.AddHostedService<Reconciler>();

var app = builder.Build();

await Schema.CreateAsync(app.Services.GetRequiredService<NpgsqlDataSource>());

app.MapPost("/events", async (CreateEventRequest request, BookingStore store) =>
{
    if (!IsValidText(request.Name) || request.Capacity is not >= 0 || request.PriceCents is not > 0)
        return Error(400, "invalid_request");

    var id = await store.CreateEventAsync(request.Name!, request.Capacity.Value, request.PriceCents.Value);
    return Results.Json(new { eventId = id.ToString() }, statusCode: 201);
});

app.MapGet("/events/{eventId}", async (string eventId, BookingStore store) =>
{
    if (!Guid.TryParse(eventId, out var id) || await store.FindEventAsync(id) is not { } ev)
        return Error(404, "not_found");

    return Results.Ok(new
    {
        eventId = ev.Id.ToString(),
        name = ev.Name,
        capacity = ev.Capacity,
        priceCents = ev.PriceCents,
        seatsBooked = ev.SeatsBooked
    });
});

// Deliberately takes no CancellationToken: a disconnecting caller must not interrupt a booking.
app.MapPost("/events/{eventId}/bookings", async (
    string eventId, BookRequest request, HttpRequest http, BookingProcessor processor) =>
{
    var key = http.Headers["Idempotency-Key"].ToString();
    if (!IsValidText(key) || key.Length > 255 || !IsValidText(request.CustomerId))
        return Error(400, "invalid_request");

    var booking = await processor.BookAsync(key, eventId, request.CustomerId!);

    return booking?.Status switch
    {
        null => Error(404, "not_found"),
        BookingStatus.Confirmed => Results.Json(new
        {
            bookingId = booking.Id.ToString(),
            eventId = booking.EventId.ToString(),
            customerId = booking.CustomerId,
            status = BookingStatus.Confirmed
        }, statusCode: 201),
        BookingStatus.SoldOut => Error(409, "sold_out"),
        BookingStatus.Declined => Error(402, "payment_declined"),
        _ => Error(503, "booking_not_completed")
    };
});

app.Run();

static IResult Error(int status, string code) => Results.Json(new { error = code }, statusCode: status);

// PostgreSQL text cannot contain NUL characters.
static bool IsValidText(string? value) => !string.IsNullOrWhiteSpace(value) && !value.Contains('\0');

record CreateEventRequest(string? Name, int? Capacity, long? PriceCents);

record BookRequest(string? CustomerId);
