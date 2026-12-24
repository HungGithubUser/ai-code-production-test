using System.Text.Json;
using BookingService;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("Postgres")
    ?? throw new InvalidOperationException("ConnectionStrings:Postgres is not configured.");
var paymentsUrl = builder.Configuration["Payments:BaseUrl"]
    ?? throw new InvalidOperationException("Payments:BaseUrl is not configured.");

builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(connectionString));
builder.Services.AddSingleton<BookingStore>();
builder.Services.AddHttpClient<PaymentClient>(client =>
{
    // The trailing slash keeps any path in the base URL when relative paths are added.
    client.BaseAddress = new Uri(paymentsUrl.TrimEnd('/') + "/");
    client.Timeout = TimeSpan.FromSeconds(10);
});
builder.Services.AddTransient<BookingProcessor>();
builder.Services.AddHostedService<PendingBookingWorker>();

var app = builder.Build();

await app.Services.GetRequiredService<BookingStore>().CreateSchemaAsync();

app.MapPost("/events", async (HttpRequest request, BookingStore store) =>
{
    var body = await ReadBodyAsync<CreateEventRequest>(request);
    if (body is not { Name: not null, Capacity: >= 0, PriceCents: > 0 } || !IsStorable(body.Name))
        return Error(StatusCodes.Status400BadRequest, "invalid_request");

    var id = await store.CreateEventAsync(body.Name, body.Capacity.Value, body.PriceCents.Value);
    return Results.Created($"/events/{id}", new { eventId = id.ToString() });
});

app.MapGet("/events/{eventId}", async (string eventId, BookingStore store) =>
{
    var found = Guid.TryParse(eventId, out var id) ? await store.FindEventAsync(id) : null;
    return found is null
        ? Error(StatusCodes.Status404NotFound, "not_found")
        : Results.Ok(new
        {
            eventId = found.Id.ToString(),
            name = found.Name,
            capacity = found.Capacity,
            priceCents = found.PriceCents,
            seatsBooked = found.SeatsBooked
        });
});

app.MapPost("/events/{eventId}/bookings", async (
    string eventId, HttpRequest request, BookingProcessor processor) =>
{
    var key = request.Headers["Idempotency-Key"].ToString();
    var body = await ReadBodyAsync<CreateBookingRequest>(request);
    if (string.IsNullOrWhiteSpace(key) || key.Length > 500 ||
        string.IsNullOrWhiteSpace(body?.CustomerId) || !IsStorable(body.CustomerId))
        return Error(StatusCodes.Status400BadRequest, "invalid_request");

    Guid? id = Guid.TryParse(eventId, out var parsed) ? parsed : null;
    var result = await processor.BookAsync(key, id, body.CustomerId);

    return result.Outcome switch
    {
        BookingOutcome.Confirmed => Results.Json(new
        {
            bookingId = result.Booking!.Id.ToString(),
            eventId = result.Booking.EventId.ToString(),
            customerId = result.Booking.CustomerId,
            status = BookingStatus.Confirmed
        }, statusCode: StatusCodes.Status201Created),
        BookingOutcome.SoldOut => Error(StatusCodes.Status409Conflict, "sold_out"),
        BookingOutcome.Declined => Error(StatusCodes.Status402PaymentRequired, "payment_declined"),
        BookingOutcome.EventNotFound => Error(StatusCodes.Status404NotFound, "not_found"),
        _ => Error(StatusCodes.Status503ServiceUnavailable, "booking_not_completed")
    };
});

app.Run();

static IResult Error(int status, string error) => Results.Json(new { error }, statusCode: status);

// PostgreSQL text cannot hold the NUL character.
static bool IsStorable(string value) => !value.Contains('\0');

static async Task<T?> ReadBodyAsync<T>(HttpRequest request) where T : class
{
    try
    {
        return await JsonSerializer.DeserializeAsync<T>(request.Body, JsonSerializerOptions.Web);
    }
    catch (JsonException)
    {
        return null;
    }
}

internal sealed record CreateEventRequest(string? Name, int? Capacity, long? PriceCents);

internal sealed record CreateBookingRequest(string? CustomerId);
