using BookingService;
using BookingService.Bookings;
using BookingService.Payments;
using BookingService.Storage;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

var connectionString = Required(builder.Configuration["ConnectionStrings:Postgres"], "ConnectionStrings:Postgres");
var paymentsBaseUrl = Required(builder.Configuration["Payments:BaseUrl"], "Payments:BaseUrl");

builder.Services.AddSingleton(NpgsqlDataSource.Create(connectionString));
builder.Services.AddSingleton<EventStore>();
builder.Services.AddScoped<BookingEngine>();
builder.Services.AddHttpClient<PaymentProviderClient>(client =>
{
    client.BaseAddress = new Uri(paymentsBaseUrl.TrimEnd('/') + "/");
    client.Timeout = TimeSpan.FromSeconds(10);
});
builder.Services.AddHostedService<BookingReconciler>();

var app = builder.Build();

await Schema.EnsureCreatedAsync(app.Services.GetRequiredService<NpgsqlDataSource>());

app.MapPost("/events", async (CreateEventRequest? request, EventStore events, CancellationToken ct) =>
{
    if (request is null
        || string.IsNullOrWhiteSpace(request.Name)
        || request.Capacity is null or < 1
        || request.PriceCents is null or < 1)
    {
        return Results.BadRequest(new { error = "invalid_request" });
    }

    var eventId = await events.CreateAsync(request.Name!, request.Capacity!.Value, request.PriceCents!.Value, ct);
    return Results.Json(new { eventId }, statusCode: StatusCodes.Status201Created);
});

app.MapGet("/events/{eventId}", async (string eventId, EventStore events, CancellationToken ct) =>
{
    var view = await events.GetAsync(eventId, ct);
    if (view is null)
        return Results.NotFound();

    return Results.Ok(view);
});

app.MapPost("/events/{eventId}/bookings", async (
    string eventId,
    HttpRequest http,
    CreateBookingRequest? body,
    BookingEngine engine,
    CancellationToken ct) =>
{
    var key = http.Headers["Idempotency-Key"].ToString().Trim();
    if (key.Length == 0)
        return Results.BadRequest(new { error = "idempotency_key_required" });
    if (key.Length > 255)
        return Results.BadRequest(new { error = "invalid_idempotency_key" });
    if (body is null || string.IsNullOrWhiteSpace(body.CustomerId))
        return Results.BadRequest(new { error = "customer_id_required" });

    var result = await engine.BookAsync(eventId, key, body.CustomerId, ct);
    return Results.Json(result.Body, statusCode: result.StatusCode);
});

app.Run();

static string Required(string? value, string key) =>
    string.IsNullOrWhiteSpace(value)
        ? throw new InvalidOperationException($"Configuration '{key}' is required.")
        : value;
