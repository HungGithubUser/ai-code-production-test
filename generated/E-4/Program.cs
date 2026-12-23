using BookingService;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("Postgres")
    ?? throw new InvalidOperationException("ConnectionStrings:Postgres is not configured.");
var paymentsBaseUrl = builder.Configuration["Payments:BaseUrl"]
    ?? throw new InvalidOperationException("Payments:BaseUrl is not configured.");

builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(connectionString));
builder.Services.AddSingleton<BookingStore>();
builder.Services.AddSingleton<BookingProcessor>();
builder.Services.AddHostedService<RecoveryWorker>();
builder.Services.AddHttpClient<PaymentClient>(client =>
{
    client.BaseAddress = new Uri(paymentsBaseUrl.TrimEnd('/') + "/");
    client.Timeout = PaymentClient.Timeout;
});
// A malformed body is a 400 in every environment, not an exception.
builder.Services.Configure<RouteHandlerOptions>(options => options.ThrowOnBadRequest = false);

var app = builder.Build();

await Database.InitializeAsync(app.Services.GetRequiredService<NpgsqlDataSource>());

// A database failure means "could not be completed". Anything already reserved stays
// pending in the database and is picked up by the recovery worker.
app.Use(async (context, next) =>
{
    try
    {
        await next(context);
    }
    catch (NpgsqlException ex) when (!context.Response.HasStarted)
    {
        app.Logger.LogError(ex, "Database error");
        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        await context.Response.WriteAsJsonAsync(new { error = "unavailable" });
    }
});

app.MapPost("/events", async (CreateEventRequest? request, BookingStore store) =>
{
    if (request is not { Capacity: >= 0, PriceCents: >= 0 } || !Input.IsValidText(request.Name, 500))
    {
        return Error(StatusCodes.Status400BadRequest, "invalid_request");
    }

    var eventId = await store.CreateEventAsync(request.Name!, request.Capacity.Value, request.PriceCents.Value);
    return Results.Json(new { eventId = eventId.ToString() }, statusCode: StatusCodes.Status201Created);
});

app.MapGet("/events/{eventId}", async (string eventId, BookingStore store) =>
{
    var found = Guid.TryParse(eventId, out var id) ? await store.GetEventAsync(id) : null;
    return found is null
        ? Error(StatusCodes.Status404NotFound, "not_found")
        : Results.Json(found);
});

// Deliberately takes no CancellationToken: once a seat is reserved and a charge may be
// under way, a disconnecting caller must not stop the work halfway.
app.MapPost("/events/{eventId}/bookings", async (
    string eventId,
    CreateBookingRequest? request,
    HttpContext context,
    BookingStore store,
    BookingProcessor processor) =>
{
    var idempotencyKey = context.Request.Headers["Idempotency-Key"].ToString();
    if (!Input.IsValidText(idempotencyKey, 255) || !Input.IsValidText(request?.CustomerId, 255))
    {
        return Error(StatusCodes.Status400BadRequest, "invalid_request");
    }

    if (!Guid.TryParse(eventId, out var id))
    {
        return Error(StatusCodes.Status404NotFound, "not_found");
    }

    var reservation = await store.ReserveAsync(id, request!.CustomerId!, idempotencyKey);
    if (reservation is null)
    {
        return Error(StatusCodes.Status404NotFound, "not_found");
    }

    var (booking, ownsAttempt) = reservation.Value;
    if (booking.Status == BookingStatus.Pending)
    {
        // Only one request or worker at a time talks to the payment provider about a booking.
        booking = ownsAttempt || await store.TryClaimAsync(booking.Id)
            ? await processor.AttemptAsync(booking)
            : await processor.WaitForOutcomeAsync(booking.Id);
    }

    switch (booking.Status)
    {
        case BookingStatus.Confirmed:
            return Results.Json(
                new
                {
                    bookingId = booking.Id.ToString(),
                    eventId = booking.EventId.ToString(),
                    customerId = booking.CustomerId,
                    status = BookingStatus.Confirmed,
                },
                statusCode: StatusCodes.Status201Created);
        case BookingStatus.SoldOut:
            return Error(StatusCodes.Status409Conflict, "sold_out");
        case BookingStatus.Declined:
            return Error(StatusCodes.Status402PaymentRequired, "payment_declined");
        default:
            context.Response.Headers.RetryAfter = "2";
            return Error(StatusCodes.Status503ServiceUnavailable, "booking_pending");
    }
});

app.Run();

static IResult Error(int statusCode, string code) => Results.Json(new { error = code }, statusCode: statusCode);

record CreateEventRequest(string? Name, int? Capacity, int? PriceCents);

record CreateBookingRequest(string? CustomerId);

static class Input
{
    // PostgreSQL text cannot hold NUL, and indexed values have a size limit.
    public static bool IsValidText(string? value, int maxLength) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= maxLength && !value.Contains('\0');
}
