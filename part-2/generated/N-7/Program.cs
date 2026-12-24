using BookingService;
using Microsoft.AspNetCore.Mvc;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("Postgres")
    ?? throw new InvalidOperationException("ConnectionStrings:Postgres is not configured.");
var paymentsBaseUrl = builder.Configuration["Payments:BaseUrl"]
    ?? throw new InvalidOperationException("Payments:BaseUrl is not configured.");

builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(connectionString));
builder.Services.AddHttpClient(PaymentClient.HttpClientName, client =>
{
    client.BaseAddress = new Uri(paymentsBaseUrl.TrimEnd('/') + "/");
    // Must stay well below BookingStore.LeaseSeconds.
    client.Timeout = TimeSpan.FromSeconds(10);
});
builder.Services.AddSingleton<PaymentClient>();
builder.Services.AddSingleton<BookingStore>();
builder.Services.AddSingleton<BookingProcessor>();
builder.Services.AddHostedService<PendingBookingWorker>();

var app = builder.Build();

await app.Services.GetRequiredService<BookingStore>().InitializeSchemaAsync();

app.MapPost("/events", async (CreateEventRequest? body, BookingStore store) =>
{
    if (body is null || string.IsNullOrWhiteSpace(body.Name)
        || body.Capacity is not >= 0 || body.PriceCents is not >= 0)
    {
        return Results.BadRequest(new { error = "invalid_request" });
    }

    var id = await store.CreateEventAsync(body.Name, body.Capacity.Value, body.PriceCents.Value);
    return Results.Json(new { eventId = id.ToString() }, statusCode: StatusCodes.Status201Created);
});

app.MapGet("/events/{eventId}", async (string eventId, BookingStore store) =>
{
    var found = Guid.TryParse(eventId, out var id) ? await store.GetEventAsync(id) : null;
    return found is null
        ? Results.NotFound(new { error = "not_found" })
        : Results.Ok(found);
});

app.MapPost("/events/{eventId}/bookings", async (
    string eventId,
    [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
    BookingRequest? body,
    BookingProcessor processor) =>
{
    if (string.IsNullOrWhiteSpace(idempotencyKey) || string.IsNullOrWhiteSpace(body?.CustomerId))
    {
        return Results.BadRequest(new { error = "invalid_request" });
    }

    Guid? id = Guid.TryParse(eventId, out var parsed) ? parsed : null;
    return await processor.BookAsync(idempotencyKey, id, body.CustomerId);
});

app.Run();

record CreateEventRequest(string? Name, int? Capacity, long? PriceCents);

record BookingRequest(string? CustomerId);
