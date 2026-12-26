using BookingService.Bookings;
using BookingService.Contracts;
using BookingService.Events;
using BookingService.Infrastructure;
using BookingService.Payments;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("Postgres")
    ?? throw new InvalidOperationException("Configuration key ConnectionStrings:Postgres is required.");
var paymentsBaseUrl = builder.Configuration["Payments:BaseUrl"]
    ?? throw new InvalidOperationException("Configuration key Payments:BaseUrl is required.");

builder.Services.AddSingleton(NpgsqlDataSource.Create(connectionString));
builder.Services.AddSingleton<Database>();

builder.Services.Configure<BookingOptions>(builder.Configuration.GetSection(BookingOptions.SectionName));

builder.Services.AddScoped<EventStore>();
builder.Services.AddScoped<BookingStore>();
builder.Services.AddScoped<BookingWorkflow>();
builder.Services.AddHostedService<BookingReconciler>();

builder.Services.AddHttpClient<PaymentClient>(client =>
{
    var baseUrl = paymentsBaseUrl.EndsWith('/') ? paymentsBaseUrl : paymentsBaseUrl + "/";
    client.BaseAddress = new Uri(baseUrl, UriKind.Absolute);
    client.Timeout = TimeSpan.FromSeconds(15);
});

var app = builder.Build();

// Creates the schema. Runs under an advisory lock, so two instances starting together do not race.
await app.Services.GetRequiredService<Database>().InitializeAsync(CancellationToken.None);

app.MapPost("/events", async (CreateEventRequest? body, EventStore events, CancellationToken ct) =>
{
    if (body is null
        || string.IsNullOrWhiteSpace(body.Name)
        || body.Capacity is null or < 1
        || body.PriceCents is null or < 0)
    {
        return Results.Json(new { error = "invalid_request" }, statusCode: 400);
    }

    var eventId = await events.CreateAsync(body.Name, body.Capacity.Value, body.PriceCents.Value, ct);
    return Results.Json(new CreateEventResponse(eventId), statusCode: 201);
});

app.MapGet("/events/{eventId:guid}", async (Guid eventId, EventStore events, CancellationToken ct) =>
{
    var found = await events.GetAsync(eventId, ct);
    return found is null
        ? Results.Json(new { error = "event_not_found" }, statusCode: 404)
        : Results.Json(found);
});

app.MapPost("/events/{eventId:guid}/bookings", async (
    Guid eventId,
    HttpRequest request,
    BookingRequest? body,
    BookingWorkflow workflow) =>
{
    var idempotencyKey = request.Headers["Idempotency-Key"].ToString();
    if (string.IsNullOrWhiteSpace(idempotencyKey) || idempotencyKey.Length > 255)
    {
        return Results.Json(new { error = "missing_idempotency_key" }, statusCode: 400);
    }

    var customerId = body?.CustomerId;
    if (string.IsNullOrWhiteSpace(customerId) || customerId.Length > 255)
    {
        return Results.Json(new { error = "missing_customer_id" }, statusCode: 400);
    }

    try
    {
        // The booking runs to completion even if the client disconnects; the payment
        // calls are bounded by the HttpClient timeout, and retries are safe by design.
        var result = await workflow.BookAsync(eventId, idempotencyKey, customerId, CancellationToken.None);
        return BookingResponse(result);
    }
    catch (PaymentUnavailableException)
    {
        // Outcome with the provider is unknown; the booking stays reserved and the same key can retry.
        return Results.Json(new { error = "booking_not_completed" }, statusCode: 503);
    }
});

app.Run();

static IResult BookingResponse(BookingResult result) => result.Outcome switch
{
    BookingOutcome.Confirmed => Results.Json(
        new BookingCreatedResponse(result.Booking!.Id, result.Booking.EventId, result.Booking.CustomerId, "confirmed"),
        statusCode: 201),
    BookingOutcome.Declined => Results.Json(new { error = "payment_declined" }, statusCode: 402),
    BookingOutcome.SoldOut => Results.Json(new { error = "sold_out" }, statusCode: 409),
    BookingOutcome.EventNotFound => Results.Json(new { error = "event_not_found" }, statusCode: 404),
    BookingOutcome.KeyMismatch => Results.Json(new { error = "idempotency_key_reused" }, statusCode: 422),
    _ => throw new InvalidOperationException($"Unexpected booking outcome {result.Outcome}.")
};
