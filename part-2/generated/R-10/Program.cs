using System.Text.Json;
using BookingService;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddSingleton(services => NpgsqlDataSource.Create(
    services.GetRequiredService<IConfiguration>().GetConnectionString("Postgres")
    ?? throw new InvalidOperationException("ConnectionStrings:Postgres is not configured.")));

builder.Services.AddHttpClient<PaymentClient>((services, client) =>
{
    var baseUrl = services.GetRequiredService<IConfiguration>()["Payments:BaseUrl"]
                  ?? throw new InvalidOperationException("Payments:BaseUrl is not configured.");
    client.BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/");
    client.Timeout = TimeSpan.FromSeconds(10);
});

builder.Services.AddSingleton<Store>();
builder.Services.AddTransient<BookingProcessor>();
builder.Services.AddHostedService<Reconciler>();

var app = builder.Build();

await app.Services.GetRequiredService<Store>().CreateSchemaAsync(CancellationToken.None);

app.MapPost("/events", async (HttpRequest request, Store store, CancellationToken ct) =>
{
    var body = await ReadBodyAsync<CreateEventRequest>(request, ct);
    if (body is not { Name: { } name, Capacity: int capacity and >= 0, PriceCents: long price and >= 0 }
        || string.IsNullOrWhiteSpace(name) || name.Contains('\0'))
        return Error(400, "invalid_request");

    var id = await store.CreateEventAsync(name, capacity, price, ct);
    return Results.Json(new { eventId = id.ToString() }, statusCode: 201);
});

app.MapGet("/events/{eventId}", async (string eventId, Store store, CancellationToken ct) =>
{
    var found = Guid.TryParse(eventId, out var id) ? await store.FindEventAsync(id, ct) : null;
    return found is null
        ? Error(404, "event_not_found")
        : Results.Json(new
        {
            eventId = found.Id.ToString(),
            name = found.Name,
            capacity = found.Capacity,
            priceCents = found.PriceCents,
            seatsBooked = found.SeatsBooked,
        });
});

app.MapPost("/events/{eventId}/bookings", async (
    string eventId, HttpRequest request, BookingProcessor processor, CancellationToken ct) =>
{
    var key = request.Headers["Idempotency-Key"].ToString();
    var body = await ReadBodyAsync<BookingRequest>(request, ct);
    if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(body?.CustomerId)
        || body.CustomerId.Contains('\0'))
        return Error(400, "invalid_request");

    var booking = await processor.BookAsync(
        key, Guid.TryParse(eventId, out var id) ? id : null, body.CustomerId);

    return booking?.Status switch
    {
        BookingStatus.Confirmed => Results.Json(new
        {
            bookingId = booking.Id.ToString(),
            eventId = booking.EventId.ToString(),
            customerId = booking.CustomerId,
            status = "confirmed",
        }, statusCode: 201),
        BookingStatus.SoldOut => Error(409, "sold_out"),
        BookingStatus.Declined => Error(402, "payment_declined"),
        BookingStatus.EventNotFound => Error(404, "event_not_found"),
        _ => Error(503, "booking_not_completed"),
    };
});

app.Run();

static IResult Error(int status, string error) => Results.Json(new { error }, statusCode: status);

static async Task<T?> ReadBodyAsync<T>(HttpRequest request, CancellationToken ct) where T : class
{
    try
    {
        return await JsonSerializer.DeserializeAsync<T>(request.Body, JsonSerializerOptions.Web, ct);
    }
    catch (JsonException)
    {
        return null;
    }
}

internal sealed record CreateEventRequest(string? Name, int? Capacity, long? PriceCents);

internal sealed record BookingRequest(string? CustomerId);
