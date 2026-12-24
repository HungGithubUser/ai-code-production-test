using BookingService;
using Microsoft.AspNetCore.Mvc;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("Postgres")
    ?? throw new InvalidOperationException("ConnectionStrings:Postgres is not configured.");
var paymentsUrl = builder.Configuration["Payments:BaseUrl"]
    ?? throw new InvalidOperationException("Payments:BaseUrl is not configured.");

builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(connectionString));
builder.Services.AddSingleton<BookingStore>();
builder.Services.AddSingleton(_ => new PaymentClient(new HttpClient(
    new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(2) })
{
    BaseAddress = new Uri(paymentsUrl.TrimEnd('/') + "/"),
    Timeout = TimeSpan.FromSeconds(10)
}));
builder.Services.AddSingleton<BookingProcessor>();
builder.Services.AddHostedService<RecoveryWorker>();

var app = builder.Build();

await app.Services.GetRequiredService<BookingStore>().InitializeAsync();

app.MapPost("/events", async (CreateEventRequest request, BookingStore store) =>
{
    if (!IsText(request.Name) || request.Capacity is not >= 0 || request.PriceCents is not >= 0)
    {
        return Error(400, "invalid_request");
    }

    var eventId = await store.CreateEventAsync(request.Name!, request.Capacity.Value, request.PriceCents.Value);
    return Results.Json(new { eventId }, statusCode: 201);
});

app.MapGet("/events/{eventId}", async (string eventId, BookingStore store) =>
    await store.GetEventAsync(eventId) is { } details
        ? Results.Ok(details)
        : Error(404, "not_found"));

// Deliberately not tied to the request's cancellation token: once started, a booking is
// finished even if the client disconnects.
app.MapPost("/events/{eventId}/bookings", async (
    string eventId,
    [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
    BookingRequest? request,
    BookingStore store,
    BookingProcessor processor) =>
{
    if (!IsText(idempotencyKey) || !IsText(request?.CustomerId))
    {
        return Error(400, "invalid_request");
    }

    var (booking, lease) = await store.ReserveAsync(idempotencyKey!, eventId, request!.CustomerId!);
    var result = lease is { } token
        ? await processor.SettleAsync(booking, token)
        : await processor.ResolveAsync(booking);

    return result?.Status switch
    {
        BookingStatus.Confirmed => Results.Json(new
        {
            bookingId = result.Id,
            eventId = result.EventId,
            customerId = result.CustomerId,
            status = result.Status
        }, statusCode: 201),
        BookingStatus.SoldOut => Error(409, "sold_out"),
        BookingStatus.Declined => Error(402, "payment_declined"),
        BookingStatus.UnknownEvent => Error(404, "not_found"),
        _ => Error(503, "booking_not_completed")
    };
});

app.Run();

// PostgreSQL text cannot contain NUL characters.
static bool IsText(string? value) => !string.IsNullOrWhiteSpace(value) && !value.Contains('\0');

static IResult Error(int status, string code) => Results.Json(new { error = code }, statusCode: status);

internal sealed record CreateEventRequest(string? Name, int? Capacity, long? PriceCents);

internal sealed record BookingRequest(string? CustomerId);
