using BookingService;
using Microsoft.AspNetCore.Mvc;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

var connectionString = new NpgsqlConnectionStringBuilder(
    builder.Configuration.GetConnectionString("Postgres")
    ?? throw new InvalidOperationException("ConnectionStrings:Postgres is not configured."));

// Two instances share the database, whose default limit is 100 connections in total.
// Replace Npgsql's default pool size of 100; an explicitly configured other value is kept.
if (connectionString.MaxPoolSize == 100)
{
    connectionString.MaxPoolSize = 40;
}

var paymentsUrl = builder.Configuration["Payments:BaseUrl"]
    ?? throw new InvalidOperationException("Payments:BaseUrl is not configured.");

builder.Services.AddSingleton(NpgsqlDataSource.Create(connectionString.ConnectionString));
builder.Services.AddSingleton<BookingStore>();
builder.Services.AddHttpClient<PaymentClient>(client =>
{
    client.BaseAddress = new Uri(paymentsUrl.TrimEnd('/') + "/");
    client.Timeout = BookingProcessor.PaymentTimeout;
});
builder.Services.AddTransient<BookingProcessor>();
builder.Services.AddHostedService<PendingBookingRecovery>();

var app = builder.Build();

await app.Services.GetRequiredService<BookingStore>().InitializeAsync();

app.MapPost("/events", async (CreateEventRequest request, BookingStore store) =>
{
    if (string.IsNullOrWhiteSpace(request.Name) || request.Name.Contains('\0')
        || request.Capacity is not >= 0 || request.PriceCents is not > 0)
    {
        return Error(StatusCodes.Status400BadRequest, "invalid_request");
    }

    var eventId = await store.CreateEventAsync(request.Name, request.Capacity.Value, request.PriceCents.Value);
    return Results.Json(new { eventId = eventId.ToString() }, statusCode: StatusCodes.Status201Created);
});

app.MapGet("/events/{eventId}", async (string eventId, BookingStore store) =>
{
    var details = Guid.TryParse(eventId, out var id) ? await store.GetEventAsync(id) : null;
    return details is null ? Error(StatusCodes.Status404NotFound, "event_not_found") : Results.Ok(details);
});

app.MapPost("/events/{eventId}/bookings", async (
    string eventId,
    [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
    BookingRequest? request,
    BookingProcessor processor) =>
{
    // Invalid requests are rejected without using up the key.
    if (string.IsNullOrWhiteSpace(idempotencyKey) || idempotencyKey.Length > 500
        || string.IsNullOrWhiteSpace(request?.CustomerId) || request.CustomerId.Contains('\0'))
    {
        return Error(StatusCodes.Status400BadRequest, "invalid_request");
    }

    Guid? id = Guid.TryParse(eventId, out var parsed) ? parsed : null;
    var booking = await processor.BookAsync(idempotencyKey, id, request.CustomerId);

    return booking.State switch
    {
        BookingState.Confirmed => Results.Json(
            new
            {
                bookingId = booking.BookingId.ToString(),
                eventId = booking.EventId!.Value.ToString(),
                customerId = booking.CustomerId,
                status = "confirmed"
            },
            statusCode: StatusCodes.Status201Created),
        BookingState.SoldOut => Error(StatusCodes.Status409Conflict, "sold_out"),
        BookingState.Declined => Error(StatusCodes.Status402PaymentRequired, "payment_declined"),
        BookingState.EventNotFound => Error(StatusCodes.Status404NotFound, "event_not_found"),
        _ => Error(StatusCodes.Status503ServiceUnavailable, "booking_not_completed")
    };
});

app.Run();

static IResult Error(int status, string error) => Results.Json(new { error }, statusCode: status);

internal sealed record CreateEventRequest(string? Name, int? Capacity, int? PriceCents);

internal sealed record BookingRequest(string? CustomerId);
