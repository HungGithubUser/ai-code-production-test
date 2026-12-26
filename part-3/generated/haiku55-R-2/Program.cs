using BookingService;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("Postgres")
    ?? throw new InvalidOperationException("Configuration key 'ConnectionStrings:Postgres' is missing.");
var paymentBaseUrl = builder.Configuration["Payments:BaseUrl"]
    ?? throw new InvalidOperationException("Configuration key 'Payments:BaseUrl' is missing.");

builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(connectionString));
builder.Services.AddScoped<BookingRepository>();
builder.Services.AddScoped<BookingWorkflow>();
builder.Services.AddHttpClient<PaymentClient>(client =>
{
    client.BaseAddress = new Uri(paymentBaseUrl.TrimEnd('/') + "/");
    client.Timeout = TimeSpan.FromSeconds(15);
});
builder.Services.AddHostedService<PaymentReconciler>();

var app = builder.Build();

await SchemaInitializer.InitializeAsync(app.Services.GetRequiredService<NpgsqlDataSource>());

app.MapPost("/events", async (CreateEventRequest? body, BookingRepository repository, CancellationToken ct) =>
{
    if (body is null || string.IsNullOrWhiteSpace(body.Name) || body.Capacity is null || body.PriceCents is null)
        return Results.Json(new { error = "invalid_event" }, statusCode: StatusCodes.Status400BadRequest);
    if (body.Capacity < 1 || body.PriceCents < 0)
        return Results.Json(new { error = "invalid_event" }, statusCode: StatusCodes.Status400BadRequest);

    var eventId = await repository.CreateEventAsync(body.Name, body.Capacity.Value, body.PriceCents.Value, ct);
    return Results.Json(new { eventId }, statusCode: StatusCodes.Status201Created);
});

app.MapGet("/events/{eventId}", async (string eventId, BookingRepository repository, CancellationToken ct) =>
{
    var ev = await repository.GetEventAsync(eventId, ct);
    if (ev is null)
        return Results.Json(new { error = "event_not_found" }, statusCode: StatusCodes.Status404NotFound);

    return Results.Json(new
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
    HttpRequest request,
    CreateBookingRequest? body,
    BookingWorkflow workflow,
    CancellationToken ct) =>
{
    var idempotencyKey = request.Headers["Idempotency-Key"].ToString();
    if (string.IsNullOrWhiteSpace(idempotencyKey))
        return Results.Json(new { error = "missing_idempotency_key" }, statusCode: StatusCodes.Status400BadRequest);
    if (body is null || string.IsNullOrWhiteSpace(body.CustomerId))
        return Results.Json(new { error = "missing_customer_id" }, statusCode: StatusCodes.Status400BadRequest);

    try
    {
        var booking = await workflow.BookAsync(eventId, idempotencyKey, body.CustomerId, ct);
        if (booking is null)
            return Results.Json(new { error = "event_not_found" }, statusCode: StatusCodes.Status404NotFound);

        return booking.State switch
        {
            BookingStates.Confirmed => Results.Json(new
            {
                bookingId = booking.BookingId,
                eventId = booking.EventId,
                customerId = booking.CustomerId,
                status = "confirmed",
            }, statusCode: StatusCodes.Status201Created),
            BookingStates.Declined => Results.Json(new { error = "payment_declined" }, statusCode: StatusCodes.Status402PaymentRequired),
            BookingStates.SoldOut => Results.Json(new { error = "sold_out" }, statusCode: StatusCodes.Status409Conflict),
            _ => Results.Json(new { error = "payment_unavailable" }, statusCode: StatusCodes.Status503ServiceUnavailable),
        };
    }
    catch (PaymentUnavailableException)
    {
        // The outcome is unknown: the client retries with the same Idempotency-Key.
        return Results.Json(new { error = "payment_unavailable" }, statusCode: StatusCodes.Status503ServiceUnavailable);
    }
});

app.Run();

public sealed record CreateEventRequest(string? Name, int? Capacity, long? PriceCents);

public sealed record CreateBookingRequest(string? CustomerId);
