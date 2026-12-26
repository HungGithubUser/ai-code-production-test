using BookingService.Bookings;
using BookingService.Contracts;
using BookingService.Data;
using BookingService.Payments;
using Microsoft.AspNetCore.Mvc;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("Postgres")
    ?? throw new InvalidOperationException("ConnectionStrings:Postgres is not configured.");
var paymentsBaseUrl = builder.Configuration["Payments:BaseUrl"]
    ?? throw new InvalidOperationException("Payments:BaseUrl is not configured.");

builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(connectionString));

builder.Services.AddHttpClient(PaymentProvider.ClientName, http =>
{
    http.BaseAddress = new Uri(paymentsBaseUrl.TrimEnd('/') + "/");
    http.Timeout = TimeSpan.FromSeconds(30);
});

builder.Services.AddSingleton<PaymentProvider>();
builder.Services.AddSingleton<EventRepository>();
builder.Services.AddSingleton<BookingWorkflow>();
builder.Services.AddHostedService<PaymentReconciler>();

var app = builder.Build();

await Database.MigrateAsync(app.Services.GetRequiredService<NpgsqlDataSource>());

app.MapPost("/events", async (CreateEventRequest? req, EventRepository events) =>
{
    if (req is null
        || string.IsNullOrWhiteSpace(req.Name)
        || req.Capacity is not int capacity || capacity < 1
        || req.PriceCents is not int priceCents || priceCents < 1)
    {
        return Results.Json(new { error = "invalid_event" }, statusCode: 400);
    }

    var eventId = await events.CreateAsync(req.Name, capacity, priceCents);
    return Results.Json(new { eventId = eventId.ToString("D") }, statusCode: 201);
});

app.MapGet("/events/{eventId}", async (string eventId, EventRepository events) =>
{
    if (!Guid.TryParse(eventId, out var id))
        return Results.NotFound();

    var ev = await events.GetAsync(id);
    if (ev is null)
        return Results.NotFound();

    return Results.Ok(new EventResponse(
        ev.Id.ToString("D"), ev.Name, ev.Capacity, ev.PriceCents, ev.SeatsBooked));
});

app.MapPost("/events/{eventId}/bookings", async (
    string eventId,
    [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
    BookingRequest? req,
    BookingWorkflow workflow) =>
{
    if (string.IsNullOrWhiteSpace(idempotencyKey) || idempotencyKey.Length > 255)
        return Results.Json(new { error = "missing_idempotency_key" }, statusCode: 400);

    if (req is null || string.IsNullOrWhiteSpace(req.CustomerId))
        return Results.Json(new { error = "missing_customer_id" }, statusCode: 400);

    if (!Guid.TryParse(eventId, out var id))
        return Results.NotFound();

    var result = await workflow.BookAsync(id, idempotencyKey, req.CustomerId);

    return result.Outcome switch
    {
        BookingOutcome.Confirmed => Results.Json(new BookingResponse(
            result.Booking!.Id.ToString("D"),
            result.Booking.EventId.ToString("D"),
            result.Booking.CustomerId,
            "confirmed"), statusCode: 201),
        BookingOutcome.SoldOut => Results.Json(new { error = "sold_out" }, statusCode: 409),
        BookingOutcome.PaymentDeclined => Results.Json(new { error = "payment_declined" }, statusCode: 402),
        BookingOutcome.EventNotFound => Results.NotFound(),
        _ => Results.Json(new { error = "payment_unavailable" }, statusCode: 503),
    };
});

app.Run();
