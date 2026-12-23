using BookingService;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddSingleton(_ =>
{
    var connectionString = new NpgsqlConnectionStringBuilder(
        builder.Configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException("ConnectionStrings:Postgres is not configured."));

    // Two instances at Npgsql's default of 100 would exceed PostgreSQL's default connection limit.
    if (connectionString.MaxPoolSize == 100)
        connectionString.MaxPoolSize = 40;

    return NpgsqlDataSource.Create(connectionString.ConnectionString);
});
builder.Services.AddSingleton<Database>();

builder.Services.AddHttpClient<PaymentClient>(client =>
{
    var baseUrl = builder.Configuration["Payments:BaseUrl"]
        ?? throw new InvalidOperationException("Payments:BaseUrl is not configured.");
    client.BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/");
    // Must stay below the booking lease (20 s), so two attempts do not overlap.
    client.Timeout = TimeSpan.FromSeconds(10);
});
builder.Services.AddTransient<BookingProcessor>();
builder.Services.AddHostedService<PendingBookingReconciler>();

var app = builder.Build();

await app.Services.GetRequiredService<Database>().InitializeAsync();

app.MapPost("/events", async (CreateEventRequest? body, Database database) =>
{
    if (body?.Name is not { } name || name.Contains('\0')
        || body.Capacity is not { } capacity || capacity < 0
        || body.PriceCents is not { } price || price < 0)
        return Error(400, "invalid_request");

    var eventId = await database.CreateEventAsync(name, capacity, price);
    return Results.Json(new { eventId }, statusCode: 201);
});

app.MapGet("/events/{eventId}", async (string eventId, Database database) =>
    await database.GetEventAsync(eventId) is { } found
        ? Results.Ok(found)
        : Error(404, "not_found"));

app.MapPost("/events/{eventId}/bookings", async (
    string eventId,
    BookRequest? body,
    HttpRequest request,
    Database database,
    BookingProcessor processor) =>
{
    var key = request.Headers["Idempotency-Key"].ToString();
    var customerId = body?.CustomerId;
    if (string.IsNullOrWhiteSpace(key) || key.Length > 500
        || string.IsNullOrWhiteSpace(customerId) || customerId.Contains('\0'))
        return Error(400, "invalid_request");

    var booking = await database.ReserveAsync(key, eventId, customerId);
    if (booking is null)
        return Error(404, "not_found");

    booking = await processor.CompleteAsync(booking, request.HttpContext.RequestAborted);

    return booking.Status switch
    {
        BookingStatus.Confirmed => Results.Json(
            new { bookingId = booking.Id, eventId = booking.EventId, customerId = booking.CustomerId, status = booking.Status },
            statusCode: 201),
        BookingStatus.SoldOut => Error(409, "sold_out"),
        BookingStatus.Declined => Error(402, "payment_declined"),
        _ => Error(503, "booking_incomplete")
    };
});

app.Run();

static IResult Error(int status, string error) => Results.Json(new { error }, statusCode: status);

internal sealed record CreateEventRequest(string? Name, int? Capacity, long? PriceCents);

internal sealed record BookRequest(string? CustomerId);
