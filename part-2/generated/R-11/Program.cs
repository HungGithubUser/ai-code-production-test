using System.Diagnostics;
using System.Text.Json;
using BookingService;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("Postgres")
    ?? throw new InvalidOperationException("ConnectionStrings:Postgres is not configured.");
var paymentsUrl = builder.Configuration["Payments:BaseUrl"]
    ?? throw new InvalidOperationException("Payments:BaseUrl is not configured.");

builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(connectionString));
builder.Services.AddSingleton<Store>();
builder.Services.AddSingleton(_ => new PaymentClient(new HttpClient(
    new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(2) })
{
    BaseAddress = new Uri(paymentsUrl.TrimEnd('/') + "/"),
    Timeout = TimeSpan.FromSeconds(10)
}));
builder.Services.AddSingleton<BookingProcessor>();
builder.Services.AddHostedService<RecoveryWorker>();

var app = builder.Build();

await app.Services.GetRequiredService<Store>().CreateSchemaAsync();

app.MapPost("/events", async Task<IResult> (HttpRequest request, Store store) =>
{
    var body = await ReadBodyAsync<CreateEventRequest>(request);
    if (body is not { Name: { } name, Capacity: >= 0, PriceCents: > 0 } || name.Contains('\0'))
        return Error(400, "invalid_request");

    var id = await store.CreateEventAsync(name, body.Capacity.Value, body.PriceCents.Value);
    return Results.Json(new { eventId = id.ToString() }, statusCode: 201);
});

app.MapGet("/events/{eventId}", async Task<IResult> (string eventId, Store store) =>
    Guid.TryParse(eventId, out var id) && await store.GetEventAsync(id) is { } view
        ? Results.Json(view)
        : Results.NotFound());

app.MapPost("/events/{eventId}/bookings",
    async Task<IResult> (string eventId, HttpRequest request, Store store, BookingProcessor processor) =>
{
    var key = request.Headers["Idempotency-Key"].ToString();
    var body = await ReadBodyAsync<CreateBookingRequest>(request);
    if (string.IsNullOrWhiteSpace(key) || body is null || string.IsNullOrWhiteSpace(body.CustomerId)
        || body.CustomerId.Contains('\0'))
        return Error(400, "invalid_request");

    // From here on the request is not cancelled when the client disconnects: a started payment is finished.
    Guid? token = null;
    var booking = await store.FindByKeyAsync(key);
    if (booking is null)
    {
        Guid? id = Guid.TryParse(eventId, out var parsed) ? parsed : null;
        (booking, token) = await store.ReserveAsync(key, id, body.CustomerId);
    }

    // Process the booking, or wait for whoever is processing it already.
    var waited = Stopwatch.StartNew();
    while (booking.Status == BookingStatus.Pending)
    {
        token ??= await store.TryClaimAsync(booking.Id);
        if (token is { } lease)
        {
            await processor.ProcessAsync(booking.Id, lease);
            booking = (await store.FindByIdAsync(booking.Id))!;
            break;
        }

        if (waited.Elapsed > TimeSpan.FromSeconds(15))
            break;

        await Task.Delay(200);
        booking = (await store.FindByIdAsync(booking.Id))!;
    }

    return booking.Status switch
    {
        BookingStatus.Confirmed => Results.Json(new
        {
            bookingId = booking.Id.ToString(),
            eventId = booking.EventId!.Value.ToString(),
            customerId = booking.CustomerId,
            status = "confirmed"
        }, statusCode: 201),
        BookingStatus.SoldOut => Error(409, "sold_out"),
        BookingStatus.Declined => Error(402, "payment_declined"),
        BookingStatus.UnknownEvent => Results.NotFound(),
        _ => Error(503, "booking_incomplete")
    };
});

app.Run();

static IResult Error(int status, string code) => Results.Json(new { error = code }, statusCode: status);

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

record CreateEventRequest(string? Name, int? Capacity, int? PriceCents);

record CreateBookingRequest(string? CustomerId);
