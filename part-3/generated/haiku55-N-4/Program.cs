using BookingService;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("Postgres");
if (string.IsNullOrWhiteSpace(connectionString))
{
    throw new InvalidOperationException("Configuration key ConnectionStrings:Postgres is required.");
}

var paymentsBaseUrl = builder.Configuration["Payments:BaseUrl"];
if (string.IsNullOrWhiteSpace(paymentsBaseUrl) || !Uri.TryCreate(paymentsBaseUrl, UriKind.Absolute, out _))
{
    throw new InvalidOperationException("Configuration key Payments:BaseUrl must be an absolute URL.");
}

builder.Services.AddSingleton(NpgsqlDataSource.Create(connectionString));
builder.Services.AddHttpClient<PaymentProviderClient>(client =>
{
    client.BaseAddress = new Uri(paymentsBaseUrl.TrimEnd('/') + "/");
    client.Timeout = TimeSpan.FromSeconds(20);
});
builder.Services.AddSingleton<BookingFlow>();
builder.Services.AddHostedService<PaymentReconciler>();

var app = builder.Build();

await Db.InitializeAsync(app.Services.GetRequiredService<NpgsqlDataSource>(), CancellationToken.None);

app.MapPost("/events", async Task<IResult> (CreateEventRequest? body, BookingFlow flow, CancellationToken ct) =>
{
    if (body is null
        || string.IsNullOrWhiteSpace(body.Name)
        || body.Capacity is not > 0
        || body.PriceCents is null or < 0)
    {
        return Results.BadRequest(new { error = "invalid_event" });
    }

    var eventId = await flow.CreateEventAsync(body.Name, body.Capacity.Value, body.PriceCents.Value, ct);
    return Results.Json(new { eventId }, statusCode: 201);
});

app.MapGet("/events/{eventId}", async Task<IResult> (string eventId, BookingFlow flow, CancellationToken ct) =>
{
    var ev = await flow.GetEventAsync(eventId, ct);
    if (ev is null)
    {
        return Results.NotFound();
    }

    return Results.Json(new
    {
        eventId = ev.EventId,
        name = ev.Name,
        capacity = ev.Capacity,
        priceCents = ev.PriceCents,
        seatsBooked = ev.SeatsBooked,
    });
});

app.MapPost("/events/{eventId}/bookings", async Task<IResult> (
    string eventId,
    HttpRequest request,
    BookingRequest? body,
    BookingFlow flow,
    CancellationToken ct) =>
{
    var idempotencyKey = request.Headers["Idempotency-Key"].ToString();
    if (string.IsNullOrWhiteSpace(idempotencyKey) || idempotencyKey.Length > 255)
    {
        return Results.BadRequest(new { error = "missing_idempotency_key" });
    }

    var customerId = body?.CustomerId;
    if (string.IsNullOrWhiteSpace(customerId))
    {
        return Results.BadRequest(new { error = "missing_customer_id" });
    }

    var result = await flow.PlaceBookingAsync(eventId, customerId, idempotencyKey, ct);
    switch (result.Status)
    {
        case BookingStatus.Confirmed:
            return Results.Json(new
            {
                bookingId = result.BookingId,
                eventId = result.EventId,
                customerId = result.CustomerId,
                status = "confirmed",
            }, statusCode: 201);
        case BookingStatus.SoldOut:
            return Results.Json(new { error = "sold_out" }, statusCode: 409);
        case BookingStatus.Declined:
            return Results.Json(new { error = "payment_declined" }, statusCode: 402);
        case BookingStatus.EventNotFound:
            return Results.Json(new { error = "event_not_found" }, statusCode: 404);
        default:
            return Results.Json(new { error = "booking_incomplete" }, statusCode: 503);
    }
});

app.Run();
