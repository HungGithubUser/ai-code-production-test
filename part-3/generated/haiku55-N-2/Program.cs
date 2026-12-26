using Npgsql;

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("Postgres")
    ?? throw new InvalidOperationException("Configuration key ConnectionStrings:Postgres is missing.");
var paymentsBaseUrl = builder.Configuration["Payments:BaseUrl"]
    ?? throw new InvalidOperationException("Configuration key Payments:BaseUrl is missing.");

builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(connectionString));
builder.Services.AddScoped<EventStore>();
builder.Services.AddScoped<BookingStore>();

builder.Services.AddHttpClient<PaymentClient>(client =>
{
    client.BaseAddress = new Uri(paymentsBaseUrl.TrimEnd('/') + "/");
    client.Timeout = TimeSpan.FromSeconds(10);
});

builder.Services.AddHostedService<PendingBookingReconciler>();

var app = builder.Build();

await DatabaseSchema.EnsureCreatedAsync(app.Services.GetRequiredService<NpgsqlDataSource>());

app.MapPost("/events", async (CreateEventRequest? request, EventStore events, CancellationToken ct) =>
{
    if (request is null
        || string.IsNullOrWhiteSpace(request.Name)
        || request.Capacity is not > 0
        || request.PriceCents is not >= 0)
    {
        return ErrorResult(400, "invalid_event");
    }

    var eventId = await events.CreateAsync(request.Name, request.Capacity!.Value, request.PriceCents!.Value, ct);
    return Results.Json(new EventCreatedResponse(eventId.ToString()), statusCode: 201);
});

app.MapGet("/events/{eventId}", async (string eventId, EventStore events, CancellationToken ct) =>
{
    if (!Guid.TryParse(eventId, out var id))
    {
        return ErrorResult(404, "event_not_found");
    }

    var found = await events.GetAsync(id, ct);
    return found is null ? ErrorResult(404, "event_not_found") : Results.Json(found);
});

app.MapPost("/events/{eventId}/bookings", async (
    string eventId,
    HttpRequest httpRequest,
    BookingRequest? request,
    BookingStore bookings,
    CancellationToken ct) =>
{
    var idempotencyKey = httpRequest.Headers["Idempotency-Key"].ToString();
    var customerId = request?.CustomerId;

    if (string.IsNullOrWhiteSpace(idempotencyKey) || string.IsNullOrWhiteSpace(customerId))
    {
        return ErrorResult(400, "invalid_request");
    }

    if (!Guid.TryParse(eventId, out var id))
    {
        return ErrorResult(404, "event_not_found");
    }

    var result = await bookings.BookAsync(id, idempotencyKey, customerId, ct);

    return result switch
    {
        Confirmed c => Results.Json(
            new BookingCreatedResponse(c.BookingId.ToString(), c.EventId.ToString(), c.CustomerId, "confirmed"),
            statusCode: 201),
        SoldOut => ErrorResult(409, "sold_out"),
        PaymentDeclined => ErrorResult(402, "payment_declined"),
        EventNotFound => ErrorResult(404, "event_not_found"),
        _ => ErrorResult(503, "booking_unavailable"),
    };
});

app.Run();

static IResult ErrorResult(int statusCode, string error) =>
    Results.Json(new { error }, statusCode: statusCode);
