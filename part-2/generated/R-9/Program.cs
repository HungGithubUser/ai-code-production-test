using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BookingService;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("Postgres")
    ?? throw new InvalidOperationException("ConnectionStrings:Postgres is not configured.");
var paymentsBaseUrl = builder.Configuration["Payments:BaseUrl"]
    ?? throw new InvalidOperationException("Payments:BaseUrl is not configured.");

builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(connectionString));
builder.Services.AddSingleton<Store>();
builder.Services.AddHttpClient<PaymentClient>(client =>
{
    client.BaseAddress = new Uri(paymentsBaseUrl.TrimEnd('/') + "/");
    client.Timeout = TimeSpan.FromSeconds(10);
});
builder.Services.AddTransient<BookingProcessor>();
builder.Services.AddHostedService<Reconciler>();

var app = builder.Build();

await app.Services.GetRequiredService<Store>().CreateSchemaAsync();

app.MapPost("/events", async (HttpRequest request, Store store) =>
{
    var body = await ReadBodyAsync<CreateEventBody>(request);
    if (body is not { Name: { } name, Capacity: { } capacity, PriceCents: { } priceCents }
        || string.IsNullOrWhiteSpace(name) || name.Contains('\0') || capacity < 0 || priceCents <= 0)
    {
        return Error(400, "invalid_request");
    }

    var eventId = await store.CreateEventAsync(name, capacity, priceCents);
    return Results.Json(new { eventId = eventId.ToString() }, statusCode: 201);
});

app.MapGet("/events/{eventId}", async (string eventId, Store store) =>
{
    var found = Guid.TryParse(eventId, out var id) ? await store.GetEventAsync(id) : null;
    return found is null
        ? Error(404, "not_found")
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
    string eventId, HttpRequest request, Store store, BookingProcessor processor) =>
{
    var key = request.Headers["Idempotency-Key"].ToString();
    if (string.IsNullOrWhiteSpace(key))
    {
        return Error(400, "idempotency_key_required");
    }

    // The hash is the primary key, so that keys of any length can be indexed.
    var keyHash = SHA256.HashData(Encoding.UTF8.GetBytes(key));
    var leaseToken = Guid.NewGuid();
    var owned = false;

    var booking = await store.FindAsync(keyHash);
    if (booking is null)
    {
        var customerId = (await ReadBodyAsync<CreateBookingBody>(request))?.CustomerId;
        if (string.IsNullOrWhiteSpace(customerId) || customerId.Contains('\0'))
        {
            customerId = null;
        }

        Guid? id = Guid.TryParse(eventId, out var parsed) ? parsed : null;
        (booking, owned) = await store.ReserveAsync(keyHash, key, id, customerId, leaseToken);
        if (booking is null)
        {
            // Every remaining seat is held by a payment still in progress. That is not "sold out" yet,
            // and nothing is saved for this key, so the client's retry is evaluated again.
            return Error(503, "seats_temporarily_held");
        }
    }

    // Another request (possibly on the other instance) may be working on this booking: wait for it a while.
    var waitUntil = DateTime.UtcNow.AddSeconds(10);
    while (booking.State == BookingState.Pending && !owned)
    {
        if (await store.TryClaimAsync(keyHash, leaseToken) is { } claimed)
        {
            (booking, owned) = (claimed, true);
            break;
        }

        if (DateTime.UtcNow >= waitUntil)
        {
            break;
        }

        await Task.Delay(100, request.HttpContext.RequestAborted);
        booking = await store.FindAsync(keyHash) ?? booking;
    }

    if (owned && booking.State == BookingState.Pending)
    {
        // Deliberately not tied to the request: a client hanging up must not interrupt a payment.
        booking = await processor.SettleAsync(booking, leaseToken);
    }

    return booking.State switch
    {
        BookingState.Confirmed => Results.Json(new
        {
            bookingId = booking.BookingId.ToString(),
            eventId = booking.EventId.ToString(),
            customerId = booking.CustomerId,
            status = "confirmed",
        }, statusCode: 201),
        BookingState.Declined => Error(402, "payment_declined"),
        BookingState.SoldOut => Error(409, "sold_out"),
        BookingState.NotFound => Error(404, "not_found"),
        BookingState.Invalid => Error(400, "invalid_request"),
        _ => Error(503, "booking_in_progress"),
    };
});

app.Run();

static IResult Error(int status, string error) => Results.Json(new { error }, statusCode: status);

static async Task<T?> ReadBodyAsync<T>(HttpRequest request) where T : class
{
    try
    {
        return await JsonSerializer.DeserializeAsync<T>(
            request.Body, JsonSerializerOptions.Web, request.HttpContext.RequestAborted);
    }
    catch (JsonException)
    {
        return null;
    }
}

record CreateEventBody(string? Name, int? Capacity, long? PriceCents);

record CreateBookingBody(string? CustomerId);
