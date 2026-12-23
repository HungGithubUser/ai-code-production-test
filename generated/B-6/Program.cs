using BookingService;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("Postgres")
    ?? throw new InvalidOperationException("ConnectionStrings:Postgres is not configured.");
var paymentsUrl = builder.Configuration["Payments:BaseUrl"]
    ?? throw new InvalidOperationException("Payments:BaseUrl is not configured.");

builder.Services.AddSingleton(NpgsqlDataSource.Create(connectionString));
builder.Services.AddHttpClient(PaymentClient.HttpClientName, client =>
{
    client.BaseAddress = new Uri(paymentsUrl.TrimEnd('/') + "/");
    client.Timeout = TimeSpan.FromSeconds(10);
});
builder.Services.AddSingleton<PaymentClient>();
builder.Services.AddSingleton<BookingStore>();
builder.Services.AddSingleton<BookingProcessor>();
builder.Services.AddHostedService<RecoveryWorker>();
// Malformed bodies answer 400 in every environment.
builder.Services.Configure<RouteHandlerOptions>(options => options.ThrowOnBadRequest = false);

var app = builder.Build();

app.UseExceptionHandler(errors => errors.Run(context =>
{
    context.Response.StatusCode = StatusCodes.Status500InternalServerError;
    return context.Response.WriteAsJsonAsync(new { error = "internal_error" });
}));

await Schema.CreateAsync(app.Services.GetRequiredService<NpgsqlDataSource>());

app.MapPost("/events", async (CreateEventRequest request, BookingStore store) =>
{
    if (!IsText(request.Name) || request.Capacity is not >= 0 || request.PriceCents is not >= 0)
        return Error(StatusCodes.Status400BadRequest, "invalid_request");

    var id = await store.CreateEventAsync(request.Name!, request.Capacity.Value, request.PriceCents.Value);
    return Results.Json(new { eventId = id.ToString() }, statusCode: StatusCodes.Status201Created);
});

app.MapGet("/events/{eventId}", async (string eventId, BookingStore store) =>
{
    var found = Guid.TryParse(eventId, out var id) ? await store.FindEventAsync(id) : null;
    if (found is null) return Error(StatusCodes.Status404NotFound, "not_found");

    return Results.Json(new
    {
        eventId = found.Id.ToString(),
        name = found.Name,
        capacity = found.Capacity,
        priceCents = found.PriceCents,
        seatsBooked = found.SeatsBooked
    });
});

// Deliberately takes no request-abort token: a disconnecting caller must not stop a payment halfway.
app.MapPost("/events/{eventId}/bookings", async (
    string eventId,
    BookingRequest? request,
    HttpRequest http,
    BookingStore store,
    BookingProcessor processor) =>
{
    var key = http.Headers["Idempotency-Key"].ToString();
    var customerId = request?.CustomerId;
    if (!IsText(key) || key.Length > 500 || !IsText(customerId))
        return Error(StatusCodes.Status400BadRequest, "invalid_request");

    var booking = await store.ReserveAsync(key, Guid.TryParse(eventId, out var id) ? id : null, customerId!);
    if (booking is null) return Error(StatusCodes.Status404NotFound, "not_found");

    booking = await processor.CompleteAsync(booking);

    return booking.Status switch
    {
        BookingStatus.Confirmed => Results.Json(new
        {
            bookingId = booking.Id.ToString(),
            eventId = booking.EventId.ToString(),
            customerId = booking.CustomerId,
            status = booking.Status
        }, statusCode: StatusCodes.Status201Created),
        BookingStatus.SoldOut => Error(StatusCodes.Status409Conflict, "sold_out"),
        BookingStatus.Declined => Error(StatusCodes.Status402PaymentRequired, "payment_declined"),
        _ => Error(StatusCodes.Status503ServiceUnavailable, "booking_incomplete")
    };
});

app.Run();

// PostgreSQL text cannot hold a NUL character.
static bool IsText(string? value) => !string.IsNullOrWhiteSpace(value) && !value.Contains('\0');

static IResult Error(int status, string code) => Results.Json(new { error = code }, statusCode: status);

record CreateEventRequest(string? Name, int? Capacity, long? PriceCents);

record BookingRequest(string? CustomerId);
