using BookingService;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("Postgres")
    ?? throw new InvalidOperationException("ConnectionStrings:Postgres is not configured.");
var paymentsBaseUrl = builder.Configuration["Payments:BaseUrl"]
    ?? throw new InvalidOperationException("Payments:BaseUrl is not configured.");

builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(connectionString));
builder.Services.AddHttpClient(PaymentClient.HttpClientName, client =>
{
    // Without the trailing slash, a path in the base URL would be dropped.
    client.BaseAddress = new Uri(paymentsBaseUrl.TrimEnd('/') + "/");
    client.Timeout = TimeSpan.FromSeconds(10);
});
builder.Services.AddSingleton<Store>();
builder.Services.AddSingleton<PaymentClient>();
builder.Services.AddSingleton<BookingProcessor>();
builder.Services.AddHostedService<RecoveryWorker>();

var app = builder.Build();

await Schema.CreateAsync(app.Services.GetRequiredService<NpgsqlDataSource>());

// Deadlocks, serialization failures and lost connections are safe for the client to retry.
app.Use(async (context, next) =>
{
    try
    {
        await next(context);
    }
    catch (NpgsqlException exception) when (exception.IsTransient && !context.Response.HasStarted)
    {
        app.Logger.LogWarning(exception, "Transient database error");
        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        await context.Response.WriteAsJsonAsync(new { error = "temporarily_unavailable" });
    }
});

app.MapPost("/events", async (CreateEventRequest request, Store store) =>
{
    if (string.IsNullOrWhiteSpace(request.Name) || request.Name.Contains('\0')
        || request.Capacity is not >= 0 || request.PriceCents is not >= 0)
    {
        return Results.BadRequest(new { error = "invalid_request" });
    }

    var id = await store.CreateEventAsync(request.Name, request.Capacity.Value, request.PriceCents.Value);
    return Results.Json(new { eventId = id.ToString() }, statusCode: StatusCodes.Status201Created);
});

app.MapGet("/events/{eventId}", async (string eventId, Store store) =>
    Guid.TryParse(eventId, out var id) && await store.GetEventAsync(id) is { } details
        ? Results.Ok(details)
        : Results.NotFound());

// Deliberately takes no request CancellationToken: a disconnect must not stop a payment halfway.
app.MapPost("/events/{eventId}/bookings",
    async (string eventId, CreateBookingRequest request, HttpRequest http, BookingProcessor processor) =>
    {
        var idempotencyKey = http.Headers["Idempotency-Key"].ToString();
        if (string.IsNullOrWhiteSpace(idempotencyKey) || idempotencyKey.Contains('\0')
            || string.IsNullOrWhiteSpace(request.CustomerId) || request.CustomerId.Contains('\0'))
        {
            return Results.BadRequest(new { error = "invalid_request" });
        }

        return await processor.BookAsync(eventId, request.CustomerId, idempotencyKey);
    });

app.Run();

internal sealed record CreateEventRequest(string? Name, int? Capacity, long? PriceCents);

internal sealed record CreateBookingRequest(string? CustomerId);
