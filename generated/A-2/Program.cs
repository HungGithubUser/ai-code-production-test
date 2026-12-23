using BookingService;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("Postgres")
    ?? throw new InvalidOperationException("ConnectionStrings:Postgres is not configured.");
var paymentsBaseUrl = builder.Configuration["Payments:BaseUrl"]
    ?? throw new InvalidOperationException("Payments:BaseUrl is not configured.");

builder.Services.AddSingleton(NpgsqlDataSource.Create(connectionString));
builder.Services.AddSingleton<Store>();
builder.Services.AddHttpClient<PaymentClient>(client =>
{
    // The trailing slash keeps any path in the base URL when relative paths are appended.
    client.BaseAddress = new Uri(paymentsBaseUrl.TrimEnd('/') + "/");
    client.Timeout = PaymentClient.Timeout;
});
builder.Services.AddTransient<BookingFlow>();
builder.Services.AddHostedService<Reconciler>();

var app = builder.Build();

await app.Services.GetRequiredService<Store>().InitializeAsync();

app.MapPost("/events", async (CreateEventRequest request, Store store) =>
{
    if (string.IsNullOrWhiteSpace(request.Name)
        || request.Capacity is not >= 0
        || request.PriceCents is not >= 0)
    {
        return Results.BadRequest(new { error = "invalid_event" });
    }

    var id = await store.CreateEventAsync(request.Name, request.Capacity.Value, request.PriceCents.Value);
    return Results.Created($"/events/{id}", new { eventId = id });
});

app.MapGet("/events/{eventId}", async (string eventId, Store store) =>
    await store.GetEventAsync(eventId) is { } found
        ? Results.Ok(found)
        : Results.NotFound(new { error = "event_not_found" }));

app.MapPost("/events/{eventId}/bookings", async (
    string eventId,
    BookingRequest request,
    HttpRequest http,
    BookingFlow flow) =>
{
    var key = http.Headers["Idempotency-Key"].ToString();
    if (string.IsNullOrWhiteSpace(key))
        return Results.BadRequest(new { error = "missing_idempotency_key" });
    if (string.IsNullOrWhiteSpace(request.CustomerId))
        return Results.BadRequest(new { error = "missing_customer_id" });

    return await flow.BookAsync(eventId, key, request.CustomerId);
});

app.Run();

record CreateEventRequest(string? Name, int? Capacity, long? PriceCents);

record BookingRequest(string? CustomerId);
