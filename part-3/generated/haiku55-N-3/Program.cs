using Microsoft.AspNetCore.Mvc;
using BookingService;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("Postgres")
    ?? throw new InvalidOperationException("Missing configuration: ConnectionStrings:Postgres");
var paymentsBaseUrl = builder.Configuration["Payments:BaseUrl"]
    ?? throw new InvalidOperationException("Missing configuration: Payments:BaseUrl");

builder.Services.AddSingleton(NpgsqlDataSource.Create(connectionString));
builder.Services.AddSingleton<Repository>();
builder.Services.AddScoped<BookingWorkflow>();
builder.Services.AddHttpClient<PaymentClient>(http =>
{
    http.BaseAddress = new Uri(paymentsBaseUrl.TrimEnd('/') + "/");
    http.Timeout = TimeSpan.FromSeconds(10);
});
builder.Services.AddHostedService<PendingBookingReconciler>();

var app = builder.Build();

await Schema.EnsureCreatedAsync(app.Services.GetRequiredService<NpgsqlDataSource>(), CancellationToken.None);

app.MapPost("/events", async (CreateEventRequest? req, Repository repo, CancellationToken ct) =>
{
    if (req is null || string.IsNullOrWhiteSpace(req.Name) || req.Capacity <= 0 || req.PriceCents <= 0)
        return Results.BadRequest(new { error = "invalid_event" });

    var eventId = Guid.NewGuid().ToString();
    await repo.InsertEventAsync(eventId, req.Name, req.Capacity, req.PriceCents, ct);
    return Results.Created($"/events/{eventId}", new { eventId });
});

app.MapGet("/events/{eventId}", async (string eventId, Repository repo, CancellationToken ct) =>
{
    var ev = await repo.GetEventAsync(eventId, ct);
    if (ev is null)
        return Results.NotFound(new { error = "event_not_found" });

    return Results.Ok(new
    {
        eventId = ev.Id,
        name = ev.Name,
        capacity = ev.Capacity,
        priceCents = ev.PriceCents,
        seatsBooked = ev.SeatsBooked,
    });
});

app.MapPost("/events/{eventId}/bookings", async (
    string eventId,
    [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
    CreateBookingRequest? body,
    BookingWorkflow workflow,
    CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(idempotencyKey) || idempotencyKey.Length > 255)
        return Results.BadRequest(new { error = "invalid_idempotency_key" });
    if (body is null || string.IsNullOrWhiteSpace(body.CustomerId))
        return Results.BadRequest(new { error = "invalid_customer_id" });

    var outcome = await workflow.BookAsync(eventId, idempotencyKey, body.CustomerId, ct);
    return outcome.Kind switch
    {
        OutcomeKind.Confirmed => Results.Json(
            new { bookingId = outcome.BookingId, eventId = outcome.EventId, customerId = outcome.CustomerId, status = "confirmed" },
            statusCode: StatusCodes.Status201Created),
        OutcomeKind.PaymentDeclined => Results.Json(new { error = "payment_declined" }, statusCode: StatusCodes.Status402PaymentRequired),
        OutcomeKind.SoldOut => Results.Json(new { error = "sold_out" }, statusCode: StatusCodes.Status409Conflict),
        OutcomeKind.EventNotFound => Results.NotFound(new { error = "event_not_found" }),
        _ => Results.Json(new { error = "booking_not_completed" }, statusCode: StatusCodes.Status503ServiceUnavailable),
    };
});

app.Run();
