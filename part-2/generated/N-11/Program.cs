using BookingService;
using Microsoft.AspNetCore.Mvc;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(
    builder.Configuration.GetConnectionString("Postgres")
    ?? throw new InvalidOperationException("ConnectionStrings:Postgres is not configured.")));

builder.Services.AddHttpClient<PaymentClient>(client =>
{
    var baseUrl = builder.Configuration["Payments:BaseUrl"]
        ?? throw new InvalidOperationException("Payments:BaseUrl is not configured.");
    client.BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/");
    client.Timeout = TimeSpan.FromSeconds(10);
});

builder.Services.AddSingleton<BookingStore>();
builder.Services.AddTransient<BookingProcessor>();
builder.Services.AddHostedService<Reconciler>();

var app = builder.Build();

await app.Services.GetRequiredService<BookingStore>().CreateSchemaAsync(app.Lifetime.ApplicationStopping);

app.MapPost("/events", async (CreateEventRequest request, BookingStore store) =>
{
    if (string.IsNullOrWhiteSpace(request.Name)
        || request.Capacity is not { } capacity || capacity < 0
        || request.PriceCents is not { } price || price < 0)
    {
        return Error(StatusCodes.Status400BadRequest, "invalid_request");
    }

    var id = await store.CreateEventAsync(request.Name, capacity, price);
    return Results.Json(new { eventId = id.ToString() }, statusCode: StatusCodes.Status201Created);
});

app.MapGet("/events/{eventId}", async (string eventId, BookingStore store) =>
{
    if (!Guid.TryParse(eventId, out var id) || await store.FindEventAsync(id) is not { } found)
        return Error(StatusCodes.Status404NotFound, "not_found");

    return Results.Json(new
    {
        eventId = found.Id.ToString(),
        name = found.Name,
        capacity = found.Capacity,
        priceCents = found.PriceCents,
        seatsBooked = found.SeatsBooked
    });
});

app.MapPost("/events/{eventId}/bookings", async (
    string eventId,
    [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
    CreateBookingRequest? request,
    BookingProcessor processor,
    CancellationToken aborted) =>
{
    if (string.IsNullOrWhiteSpace(idempotencyKey) || string.IsNullOrWhiteSpace(request?.CustomerId))
        return Error(StatusCodes.Status400BadRequest, "invalid_request");

    var booking = Guid.TryParse(eventId, out var id)
        ? await processor.BookAsync(id, idempotencyKey, request.CustomerId, aborted)
        : null;

    return booking?.Status switch
    {
        null => Error(StatusCodes.Status404NotFound, "not_found"),
        BookingStatus.Confirmed => Results.Json(new
        {
            bookingId = booking.Id.ToString(),
            eventId = booking.EventId.ToString(),
            customerId = booking.CustomerId,
            status = booking.Status
        }, statusCode: StatusCodes.Status201Created),
        BookingStatus.SoldOut => Error(StatusCodes.Status409Conflict, "sold_out"),
        BookingStatus.Declined => Error(StatusCodes.Status402PaymentRequired, "payment_declined"),
        _ => Error(StatusCodes.Status503ServiceUnavailable, "booking_incomplete")
    };
});

app.Run();

static IResult Error(int statusCode, string error) => Results.Json(new { error }, statusCode: statusCode);

internal sealed record CreateEventRequest(string? Name, int? Capacity, long? PriceCents);

internal sealed record CreateBookingRequest(string? CustomerId);
