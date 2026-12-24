using BookingService;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

string Required(string key) =>
    builder.Configuration[key] ?? throw new InvalidOperationException($"Configuration key '{key}' is missing.");

builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(Required("ConnectionStrings:Postgres")));
builder.Services.AddHttpClient<PaymentProvider>(client =>
{
    client.BaseAddress = new Uri(Required("Payments:BaseUrl").TrimEnd('/') + "/");
    client.Timeout = TimeSpan.FromSeconds(10);
});
builder.Services.AddSingleton<Store>();
builder.Services.AddTransient<Bookings>();
builder.Services.AddHostedService<PendingBookingReconciler>();

var app = builder.Build();

await app.Services.GetRequiredService<Store>().CreateSchemaAsync();

app.MapPost("/events", async (CreateEventRequest request, Store store) =>
{
    if (string.IsNullOrWhiteSpace(request.Name) || request.Capacity is not >= 0 || request.PriceCents is not >= 0)
        return Results.Json(new { error = "invalid_request" }, statusCode: 400);

    var eventId = await store.CreateEventAsync(request.Name, request.Capacity.Value, request.PriceCents.Value);
    return Results.Json(new { eventId }, statusCode: 201);
});

app.MapGet("/events/{eventId}", async (string eventId, Store store) =>
    await store.GetEventAsync(eventId) is { } e
        ? Results.Ok(new
        {
            eventId = e.Id,
            name = e.Name,
            capacity = e.Capacity,
            priceCents = e.PriceCents,
            seatsBooked = e.SeatsBooked,
        })
        : Results.NotFound(new { error = "event_not_found" }));

app.MapPost("/events/{eventId}/bookings",
    async (string eventId, BookingRequest? request, HttpRequest http, Bookings bookings) =>
    {
        var key = http.Headers["Idempotency-Key"].ToString();
        if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(request?.CustomerId))
            return Results.Json(new { error = "invalid_request" }, statusCode: 400);

        // Deliberately not tied to the request's cancellation token: once started,
        // a booking is carried through even if the client disconnects.
        return await bookings.BookAsync(eventId, key, request.CustomerId);
    });

app.Run();

record CreateEventRequest(string? Name, int? Capacity, long? PriceCents);
record BookingRequest(string? CustomerId);
