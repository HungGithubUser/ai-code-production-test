using BookingService;
using Microsoft.AspNetCore.Mvc;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddSingleton(services =>
{
    var connectionString = services.GetRequiredService<IConfiguration>().GetConnectionString("Postgres")
        ?? throw new InvalidOperationException("ConnectionStrings:Postgres is not configured.");
    return NpgsqlDataSource.Create(connectionString);
});

builder.Services.AddHttpClient(PaymentClient.HttpClientName, (services, client) =>
{
    var baseUrl = services.GetRequiredService<IConfiguration>()["Payments:BaseUrl"]
        ?? throw new InvalidOperationException("Payments:BaseUrl is not configured.");
    client.BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/");
    client.Timeout = TimeSpan.FromSeconds(10);
});

builder.Services.AddSingleton<BookingStore>();
builder.Services.AddSingleton<PaymentClient>();
builder.Services.AddSingleton<BookingProcessor>();
builder.Services.AddHostedService<Reconciler>();

var app = builder.Build();

await app.Services.GetRequiredService<BookingStore>().CreateSchemaAsync();

app.MapPost("/events", async (CreateEventRequest? body, BookingStore store) =>
{
    if (body?.Name is not { } name || !IsValidText(name)
        || body.Capacity is not { } capacity || capacity < 0
        || body.PriceCents is not { } price || price < 0)
        return InvalidRequest();

    var id = await store.CreateEventAsync(name, capacity, price);
    return Results.Created($"/events/{id}", new { eventId = id.ToString() });
});

app.MapGet("/events/{eventId}", async (string eventId, BookingStore store) =>
{
    if (!Guid.TryParse(eventId, out var id) || await store.FindEventAsync(id) is not { } found)
        return Results.NotFound();

    return Results.Ok(new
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
    CreateBookingRequest? body,
    BookingProcessor processor) =>
{
    // The key is indexed, and PostgreSQL limits the size of an index entry.
    if (!IsValidText(idempotencyKey) || idempotencyKey!.Length > 1000 || !IsValidText(body?.CustomerId))
        return InvalidRequest();

    Guid? id = Guid.TryParse(eventId, out var parsed) ? parsed : null;
    var booking = await processor.BookAsync(idempotencyKey, id, body!.CustomerId!);

    return booking?.Status switch
    {
        BookingStatus.Confirmed => Results.Json(
            new
            {
                bookingId = booking.Id.ToString(),
                eventId = booking.EventId!.Value.ToString(),
                customerId = booking.CustomerId,
                status = "confirmed"
            },
            statusCode: StatusCodes.Status201Created),
        BookingStatus.SoldOut => Error("sold_out", StatusCodes.Status409Conflict),
        BookingStatus.Declined => Error("payment_declined", StatusCodes.Status402PaymentRequired),
        BookingStatus.EventNotFound => Results.NotFound(),
        _ => Error("booking_not_completed", StatusCodes.Status503ServiceUnavailable)
    };
});

app.Run();

// PostgreSQL text cannot contain the NUL character.
static bool IsValidText(string? value) => !string.IsNullOrWhiteSpace(value) && !value.Contains('\0');

static IResult Error(string code, int statusCode) => Results.Json(new { error = code }, statusCode: statusCode);

static IResult InvalidRequest() => Error("invalid_request", StatusCodes.Status400BadRequest);

internal sealed record CreateEventRequest(string? Name, int? Capacity, long? PriceCents);

internal sealed record CreateBookingRequest(string? CustomerId);
