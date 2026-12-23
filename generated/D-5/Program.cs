using BookingService;
using Microsoft.AspNetCore.Mvc;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("Postgres")
    ?? throw new InvalidOperationException("Configuration key ConnectionStrings:Postgres is required.");
var paymentsBaseUrl = builder.Configuration["Payments:BaseUrl"]
    ?? throw new InvalidOperationException("Configuration key Payments:BaseUrl is required.");

builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(connectionString));
builder.Services.AddSingleton<BookingStore>();
builder.Services.AddHttpClient<PaymentClient>(client =>
{
    // The trailing slash keeps any path prefix in the base URL.
    client.BaseAddress = new Uri(paymentsBaseUrl.TrimEnd('/') + "/");
    // Must stay well below BookingStore.AbandonAfter.
    client.Timeout = TimeSpan.FromSeconds(10);
});
builder.Services.AddHostedService<Reconciler>();

var app = builder.Build();

await app.Services.GetRequiredService<BookingStore>().InitializeAsync();

app.MapPost("/events", async (CreateEventRequest? body, BookingStore store) =>
{
    if (body is null || string.IsNullOrWhiteSpace(body.Name) || body.Name.Contains('\0')
        || body.Capacity is not >= 0 || body.PriceCents is not >= 0)
    {
        return Error(400, "invalid_request");
    }

    var eventId = await store.CreateEventAsync(body.Name, body.Capacity.Value, body.PriceCents.Value);
    return Results.Json(new { eventId = eventId.ToString() }, statusCode: 201);
});

app.MapGet("/events/{eventId}", async (string eventId, BookingStore store) =>
{
    var found = Guid.TryParse(eventId, out var id) ? await store.GetEventAsync(id) : null;
    return found is null ? Error(404, "not_found") : Results.Json(found);
});

app.MapPost("/events/{eventId}/bookings", async (
    string eventId,
    [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
    BookingRequest? body,
    BookingStore store,
    PaymentClient payments) =>
{
    var customerId = body?.CustomerId;
    if (!IsValidToken(idempotencyKey) || !IsValidToken(customerId))
    {
        return Error(400, "invalid_request");
    }

    if (!Guid.TryParse(eventId, out var id))
    {
        return Error(404, "not_found");
    }

    // Step 1: hold a seat (or find the earlier attempt with this key) before any money moves.
    var reservation = await store.ReserveAsync(id, customerId!, idempotencyKey!);
    switch (reservation.Outcome)
    {
        case ReserveOutcome.EventNotFound:
            return Error(404, "not_found");
        case ReserveOutcome.SoldOut:
            return Error(409, "sold_out");
    }

    var booking = reservation.Booking!;
    if (booking.Status == BookingStatus.Confirmed)
    {
        return Confirmed(booking);
    }
    if (booking.Status == BookingStatus.Declined)
    {
        return Error(402, "payment_declined");
    }

    // Step 2: charge, outside any database transaction. The booking id is the provider's
    // idempotency key, so repeating this for a pending booking never charges twice.
    // Deliberately not tied to the client's connection: a disconnect must not abort a charge halfway.
    var charge = booking.AmountCents == 0
        ? ChargeResult.Succeeded
        : await payments.ChargeAsync(booking.Id, booking.CustomerId, booking.AmountCents);

    // Step 3: record the result.
    switch (charge)
    {
        case ChargeResult.Succeeded:
            if (await store.ConfirmAsync(booking.Id))
            {
                return Confirmed(booking);
            }
            // The booking was given up in the meantime, so this charge has to be returned.
            await store.ScheduleCheckAsync(booking.Id);
            return Error(503, "booking_not_completed");

        case ChargeResult.Declined:
            // False means a concurrent duplicate of this request has already confirmed the booking.
            return await store.DeclineAsync(booking.Id)
                ? Error(402, "payment_declined")
                : Confirmed(booking);

        default:
            // Unknown whether money was taken. The seat stays held: a retry with the same key
            // finishes the booking, otherwise the Reconciler releases it and refunds.
            return Error(502, "payment_unavailable");
    }
});

app.Run();

static IResult Error(int status, string code) => Results.Json(new { error = code }, statusCode: status);

static IResult Confirmed(Booking booking) => Results.Json(
    new
    {
        bookingId = booking.Id.ToString(),
        eventId = booking.EventId.ToString(),
        customerId = booking.CustomerId,
        status = "confirmed"
    },
    statusCode: 201);

// The length limit keeps values within what a PostgreSQL index entry can hold.
static bool IsValidToken(string? value) =>
    !string.IsNullOrWhiteSpace(value) && value.Length <= 255 && !value.Contains('\0');

record CreateEventRequest(string? Name, int? Capacity, long? PriceCents);

record BookingRequest(string? CustomerId);
