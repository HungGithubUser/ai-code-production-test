using BookingService;
using Npgsql;
using static BookingService.Responses;

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("Postgres")
    ?? throw new InvalidOperationException("Configuration 'ConnectionStrings:Postgres' is missing.");
var paymentsBaseUrl = builder.Configuration["Payments:BaseUrl"]
    ?? throw new InvalidOperationException("Configuration 'Payments:BaseUrl' is missing.");

builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(connectionString));
builder.Services.AddSingleton<Repository>();

builder.Services.AddHttpClient<PaymentProvider>(client =>
{
    client.BaseAddress = new Uri(paymentsBaseUrl.TrimEnd('/') + "/");
    // Must stay well below BookingWorkflow.ReservationTimeout (see BookingWorkflow).
    client.Timeout = TimeSpan.FromSeconds(15);
});

builder.Services.AddScoped<BookingWorkflow>();
builder.Services.AddHostedService<StaleBookingSweeper>();

var app = builder.Build();

// Create the schema before serving traffic.
await app.Services.GetRequiredService<Repository>().EnsureSchemaAsync();

app.MapPost("/events", async (CreateEventRequest? request, Repository repository, CancellationToken ct) =>
{
    var name = request?.Name;
    var capacity = request?.Capacity;
    var priceCents = request?.PriceCents;

    if (string.IsNullOrWhiteSpace(name) || capacity is null || capacity < 1 || priceCents is null || priceCents < 1)
        return Respond(400, new { error = "invalid_request" });

    var eventId = await repository.CreateEventAsync(name, capacity.Value, priceCents.Value, ct);
    return Respond(201, new { eventId });
});

app.MapGet("/events/{eventId}", async (string eventId, Repository repository, CancellationToken ct) =>
{
    var ev = await repository.GetEventAsync(eventId, ct);
    if (ev is null)
        return Respond(404, new { error = "event_not_found" });

    return Respond(200, new
    {
        eventId = ev.EventId,
        name = ev.Name,
        capacity = ev.Capacity,
        priceCents = ev.PriceCents,
        seatsBooked = ev.SeatsBooked,
    });
});

app.MapPost("/events/{eventId}/bookings", async (
    string eventId,
    HttpRequest http,
    BookingRequest? request,
    BookingWorkflow workflow,
    ILogger<Program> logger) =>
{
    var idempotencyKey = http.Headers["Idempotency-Key"].ToString();
    var customerId = request?.CustomerId;

    if (string.IsNullOrWhiteSpace(idempotencyKey) || idempotencyKey.Length > 255 || string.IsNullOrWhiteSpace(customerId))
        return Respond(400, new { error = "invalid_request" });

    try
    {
        // The workflow is not tied to the client connection: once a seat is reserved,
        // its outcome must be recorded even if the client goes away.
        var result = await workflow.BookAsync(eventId, customerId, idempotencyKey);

        return result.Kind switch
        {
            BookingResultKind.Confirmed => Respond(201, new
            {
                bookingId = result.Booking!.BookingId,
                eventId = result.Booking.EventId,
                customerId = result.Booking.CustomerId,
                status = "confirmed",
            }),
            BookingResultKind.SoldOut => Respond(409, new { error = "sold_out" }),
            BookingResultKind.PaymentDeclined => Respond(402, new { error = "payment_declined" }),
            BookingResultKind.Expired => Respond(409, new { error = "booking_expired" }),
            BookingResultKind.EventNotFound => Respond(404, new { error = "event_not_found" }),
            BookingResultKind.KeyReused => Respond(422, new { error = "idempotency_key_reused" }),
            _ => Respond(500, new { error = "unexpected_state" }),
        };
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "Booking request for event {EventId} could not be completed", eventId);
        return Respond(503, new { error = "booking_unavailable" });
    }
});

app.Run();
