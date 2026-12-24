using BookingService;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddSingleton(services =>
{
    var connectionString = services.GetRequiredService<IConfiguration>().GetConnectionString("Postgres")
        ?? throw new InvalidOperationException("ConnectionStrings:Postgres is not configured.");
    return NpgsqlDataSource.Create(connectionString);
});

builder.Services.AddHttpClient<PaymentClient>((services, http) =>
{
    var baseUrl = services.GetRequiredService<IConfiguration>()["Payments:BaseUrl"]
        ?? throw new InvalidOperationException("Payments:BaseUrl is not configured.");
    // The trailing slash keeps any path in the base URL when relative paths are appended.
    http.BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/");
    http.Timeout = TimeSpan.FromSeconds(10);
});

builder.Services.AddSingleton<BookingStore>();
builder.Services.AddTransient<BookingProcessor>();
builder.Services.AddHostedService<PendingBookingRecovery>();

var app = builder.Build();

await app.Services.GetRequiredService<BookingStore>().InitializeAsync();

app.MapPost("/events", async (CreateEventRequest request, BookingStore store) =>
{
    if (string.IsNullOrWhiteSpace(request.Name) || request.Capacity is not >= 0 || request.PriceCents is not >= 0)
        return Error(400, "invalid_request");

    var id = await store.CreateEventAsync(request.Name, request.Capacity.Value, request.PriceCents.Value);
    return Results.Json(new { eventId = id.ToString() }, statusCode: 201);
});

app.MapGet("/events/{eventId}", async (string eventId, BookingStore store) =>
{
    var details = Guid.TryParse(eventId, out var id) ? await store.GetEventAsync(id) : null;
    return details is null ? Error(404, "not_found") : Results.Ok(details);
});

app.MapPost("/events/{eventId}/bookings", async (
    string eventId,
    HttpRequest http,
    CreateBookingRequest request,
    BookingProcessor processor) =>
{
    var idempotencyKey = http.Headers["Idempotency-Key"].ToString();
    if (string.IsNullOrWhiteSpace(idempotencyKey) || string.IsNullOrWhiteSpace(request.CustomerId))
        return Error(400, "invalid_request");

    Guid? id = Guid.TryParse(eventId, out var parsed) ? parsed : null;
    var booking = await processor.BookAsync(id, idempotencyKey, request.CustomerId);

    return booking?.Status switch
    {
        null => Error(404, "not_found"),
        BookingStatus.Confirmed => Results.Json(new
        {
            bookingId = booking.Id.ToString(),
            eventId = booking.EventId.ToString(),
            customerId = booking.CustomerId,
            status = booking.Status
        }, statusCode: 201),
        BookingStatus.SoldOut => Error(409, "sold_out"),
        BookingStatus.Declined => Error(402, "payment_declined"),
        _ => Error(503, "booking_incomplete")
    };
});

app.Run();

static IResult Error(int statusCode, string error) => Results.Json(new { error }, statusCode: statusCode);

record CreateEventRequest(string? Name, int? Capacity, long? PriceCents);

record CreateBookingRequest(string? CustomerId);
