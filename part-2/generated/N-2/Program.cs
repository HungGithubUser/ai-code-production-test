using BookingService;
using Microsoft.AspNetCore.Mvc;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddSingleton(services => NpgsqlDataSource.Create(
    services.GetRequiredService<IConfiguration>().GetConnectionString("Postgres")
    ?? throw new InvalidOperationException("ConnectionStrings:Postgres is not configured")));
builder.Services.AddSingleton<Store>();
builder.Services.AddHttpClient<PaymentClient>((services, http) =>
{
    var baseUrl = services.GetRequiredService<IConfiguration>()["Payments:BaseUrl"]
        ?? throw new InvalidOperationException("Payments:BaseUrl is not configured");
    http.BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/");
    http.Timeout = TimeSpan.FromSeconds(10);
});
builder.Services.AddTransient<Bookings>();
builder.Services.AddHostedService<RecoveryWorker>();

var app = builder.Build();

await app.Services.GetRequiredService<Store>().CreateSchemaAsync();

app.MapPost("/events", async (CreateEventRequest request, Store store) =>
{
    if (string.IsNullOrWhiteSpace(request.Name) || request.Name.Contains('\0')
        || request.Capacity is not >= 0 || request.PriceCents is not >= 0)
        return Results.Json(new { error = "invalid_request" }, statusCode: 400);

    var id = await store.CreateEventAsync(request.Name, request.Capacity.Value, request.PriceCents.Value);
    return Results.Json(new { eventId = id.ToString() }, statusCode: 201);
});

app.MapGet("/events/{eventId}", async (string eventId, Store store) =>
{
    var found = Guid.TryParse(eventId, out var id) ? await store.FindEventAsync(id) : null;
    if (found is null)
        return Results.Json(new { error = "event_not_found" }, statusCode: 404);

    return Results.Json(new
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
    BookingRequest? request,
    Bookings bookings) =>
{
    var customerId = request?.CustomerId;
    if (string.IsNullOrWhiteSpace(idempotencyKey)
        || string.IsNullOrWhiteSpace(customerId) || customerId.Contains('\0'))
        return Results.Json(new { error = "invalid_request" }, statusCode: 400);

    try
    {
        return await bookings.BookAsync(
            idempotencyKey,
            Guid.TryParse(eventId, out var id) ? id : null,
            customerId);
    }
    catch (PaymentUnavailableException)
    {
        return Bookings.Unavailable();
    }
});

app.Run();

internal sealed record CreateEventRequest(string? Name, int? Capacity, long? PriceCents);

internal sealed record BookingRequest(string? CustomerId);
