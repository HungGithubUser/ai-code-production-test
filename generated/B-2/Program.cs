using System.Text.Json;
using BookingService;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddSingleton(services =>
{
    var connectionString = services.GetRequiredService<IConfiguration>().GetConnectionString("Postgres")
        ?? throw new InvalidOperationException("ConnectionStrings:Postgres is not configured.");
    var dataSource = new NpgsqlDataSourceBuilder(connectionString);
    dataSource.ConnectionStringBuilder.Timeout = 10;
    dataSource.ConnectionStringBuilder.CommandTimeout = 10;
    return dataSource.Build();
});

builder.Services.AddHttpClient<PaymentClient>((services, client) =>
{
    var baseUrl = services.GetRequiredService<IConfiguration>()["Payments:BaseUrl"]
        ?? throw new InvalidOperationException("Payments:BaseUrl is not configured.");
    // The trailing slash keeps any path in the base URL when relative paths are added.
    client.BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/");
    client.Timeout = TimeSpan.FromSeconds(10);
});

builder.Services.AddSingleton<Store>();
builder.Services.AddTransient<BookingProcessor>();
builder.Services.AddHostedService<PendingBookingWorker>();

var app = builder.Build();

// Unexpected errors, such as an unavailable database or a deadlock, are safe to retry.
app.UseExceptionHandler(errors => errors.Run(async context =>
{
    context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
    await context.Response.WriteAsJsonAsync(new { error = "unavailable" });
}));

await app.Services.GetRequiredService<Store>().CreateSchemaAsync();

app.MapPost("/events", async (HttpRequest request, Store store) =>
{
    var body = await ReadBodyAsync<CreateEventRequest>(request);
    if (body is not { Capacity: >= 0, PriceCents: >= 0 } || !IsValidText(body.Name))
    {
        return Error(StatusCodes.Status400BadRequest, "invalid_request");
    }

    var eventId = await store.CreateEventAsync(body.Name!, body.Capacity.Value, body.PriceCents.Value);
    return Results.Json(new { eventId }, statusCode: StatusCodes.Status201Created);
});

app.MapGet("/events/{eventId}", async (string eventId, Store store) =>
{
    var found = IsValidText(eventId) ? await store.GetEventAsync(eventId) : null;
    return found is null ? Error(StatusCodes.Status404NotFound, "event_not_found") : Results.Json(found);
});

app.MapPost("/events/{eventId}/bookings", async (string eventId, HttpRequest request, BookingProcessor processor) =>
{
    var key = request.Headers["Idempotency-Key"].ToString();
    var body = await ReadBodyAsync<CreateBookingRequest>(request);

    // The length limit keeps the key within what a database index can hold.
    if (!IsValidText(key) || key.Length > 512 || !IsValidText(body?.CustomerId))
    {
        return Error(StatusCodes.Status400BadRequest, "invalid_request");
    }
    if (!IsValidText(eventId))
    {
        return Error(StatusCodes.Status404NotFound, "event_not_found");
    }

    var booking = await processor.BookAsync(key, eventId, body!.CustomerId!);
    return booking.Status switch
    {
        BookingStatus.Confirmed => Results.Json(
            new { bookingId = booking.Id, eventId = booking.EventId, customerId = booking.CustomerId, status = booking.Status },
            statusCode: StatusCodes.Status201Created),
        BookingStatus.SoldOut => Error(StatusCodes.Status409Conflict, "sold_out"),
        BookingStatus.Declined => Error(StatusCodes.Status402PaymentRequired, "payment_declined"),
        BookingStatus.EventNotFound => Error(StatusCodes.Status404NotFound, "event_not_found"),
        _ => Error(StatusCodes.Status503ServiceUnavailable, "booking_incomplete")
    };
});

app.Run();

static IResult Error(int statusCode, string error) => Results.Json(new { error }, statusCode: statusCode);

// PostgreSQL text cannot hold the NUL character.
static bool IsValidText(string? value) => !string.IsNullOrWhiteSpace(value) && !value.Contains('\0');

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

internal sealed record CreateEventRequest(string? Name, int? Capacity, long? PriceCents);

internal sealed record CreateBookingRequest(string? CustomerId);
