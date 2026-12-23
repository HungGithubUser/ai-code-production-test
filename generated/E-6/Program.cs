using BookingService;
using Npgsql;

const int MaxIdentifierLength = 255;

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("Postgres")
    ?? throw new InvalidOperationException("ConnectionStrings:Postgres is not configured.");
var paymentsUrl = builder.Configuration["Payments:BaseUrl"]
    ?? throw new InvalidOperationException("Payments:BaseUrl is not configured.");

var database = new NpgsqlConnectionStringBuilder(connectionString)
{
    Timeout = 5,         // seconds to connect
    CommandTimeout = 10  // seconds per statement
};
builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(database.ConnectionString));
builder.Services.AddHttpClient(PaymentClient.HttpClientName, client =>
{
    client.BaseAddress = new Uri(paymentsUrl.TrimEnd('/') + "/");
    client.Timeout = TimeSpan.FromSeconds(10);
});
builder.Services.AddSingleton<BookingStore>();
builder.Services.AddSingleton<PaymentClient>();
builder.Services.AddHostedService<Reconciler>();

var app = builder.Build();

await app.Services.GetRequiredService<BookingStore>().InitializeAsync();

app.MapPost("/events", async (CreateEventRequest request, BookingStore store) =>
{
    if (!IsText(request.Name) || request.Capacity is not >= 0 || request.PriceCents is not >= 0)
        return Error(StatusCodes.Status400BadRequest, "invalid_request");

    var id = await store.CreateEventAsync(request.Name!, request.Capacity.Value, request.PriceCents.Value);
    return Results.Json(new { eventId = id.ToString() }, statusCode: StatusCodes.Status201Created);
});

app.MapGet("/events/{eventId}", async (string eventId, BookingStore store) =>
    Guid.TryParse(eventId, out var id) && await store.GetEventAsync(id) is { } found
        ? Results.Ok(found)
        : Results.NotFound());

// Deliberately takes no CancellationToken: once a seat is held and a charge may be under way,
// a caller that disconnects must not stop the work from being finished and saved.
app.MapPost("/events/{eventId}/bookings", async (
    string eventId, BookingRequest request, HttpRequest http, BookingStore store, PaymentClient payments) =>
{
    var key = http.Headers["Idempotency-Key"].ToString();
    var customerId = request.CustomerId;
    if (!IsIdentifier(key) || !IsIdentifier(customerId))
        return Error(StatusCodes.Status400BadRequest, "invalid_request");

    if (!Guid.TryParse(eventId, out var id) || await store.ReserveAsync(id, customerId!, key) is not { } booking)
        return Results.NotFound();

    var status = booking.Status;
    if (status == BookingStatus.Pending)
    {
        // New booking, or a retry of one with an unknown outcome. Same provider key, so at most one charge.
        var charge = await payments.ChargeAsync(booking);
        switch (charge.Outcome)
        {
            case ChargeOutcome.Succeeded:
                await store.ConfirmAsync(booking.Id, charge.ChargeId!);
                break;
            case ChargeOutcome.Declined:
                await store.DeclineAsync(booking.Id);
                break;
            case ChargeOutcome.Refunded:
                await store.ExpireAsync(booking.Id, TimeSpan.Zero);
                break;
        }

        // Answer with what was saved: another request or instance may have settled it first.
        status = await store.GetStatusAsync(booking.Id);
    }

    return status switch
    {
        BookingStatus.Confirmed => Results.Json(new
        {
            bookingId = booking.Id.ToString(),
            eventId = booking.EventId.ToString(),
            customerId = booking.CustomerId,
            status = BookingStatus.Confirmed
        }, statusCode: StatusCodes.Status201Created),
        BookingStatus.SoldOut => Error(StatusCodes.Status409Conflict, "sold_out"),
        BookingStatus.Declined => Error(StatusCodes.Status402PaymentRequired, "payment_declined"),
        BookingStatus.Pending => Error(StatusCodes.Status503ServiceUnavailable, "booking_pending"),
        _ => Error(StatusCodes.Status503ServiceUnavailable, "booking_failed")
    };
});

app.Run();

static IResult Error(int statusCode, string error) => Results.Json(new { error }, statusCode: statusCode);

// PostgreSQL text cannot hold the NUL character.
static bool IsText(string? value) => !string.IsNullOrWhiteSpace(value) && !value.Contains('\0');

// The length limit keeps the unique index entry within what PostgreSQL can store.
static bool IsIdentifier(string? value) => IsText(value) && value!.Length <= MaxIdentifierLength;

internal sealed record CreateEventRequest(string? Name, int? Capacity, int? PriceCents);

internal sealed record BookingRequest(string? CustomerId);
