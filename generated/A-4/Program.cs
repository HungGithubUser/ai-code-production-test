using BookingService;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

string Required(string key) =>
    builder.Configuration[key] is { Length: > 0 } value
        ? value
        : throw new InvalidOperationException($"Configuration key '{key}' is missing.");

// Read lazily so that configuration added by the host is taken into account.
builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(Required("ConnectionStrings:Postgres")));
builder.Services.AddHttpClient(PaymentClient.HttpClientName, client =>
{
    client.BaseAddress = new Uri(Required("Payments:BaseUrl").TrimEnd('/') + "/");
    // Must stay well below BookingStore.Lease, so that attempts for one booking do not overlap.
    client.Timeout = TimeSpan.FromSeconds(10);
});
builder.Services.AddSingleton<BookingStore>();
builder.Services.AddSingleton<PaymentClient>();
builder.Services.AddSingleton<BookingProcessor>();
builder.Services.AddHostedService<PaymentRecoveryService>();

var app = builder.Build();

_ = Required("Payments:BaseUrl"); // fail at startup, not on the first booking
await app.Services.GetRequiredService<BookingStore>().InitializeAsync();

app.MapPost("/events", async (CreateEventRequest request, BookingStore store) =>
{
    if (!Text.IsValid(request.Name) || request.Capacity is not >= 0 || request.PriceCents is not > 0)
        return Results.BadRequest(new { error = "invalid_event" });

    var eventId = await store.CreateEventAsync(request.Name!, request.Capacity.Value, request.PriceCents.Value);
    return Results.Json(new { eventId }, statusCode: StatusCodes.Status201Created);
});

app.MapGet("/events/{eventId}", async (string eventId, BookingStore store) =>
    await store.GetEventAsync(eventId) is { } details
        ? Results.Ok(details)
        : Results.NotFound(new { error = "event_not_found" }));

app.MapPost("/events/{eventId}/bookings",
    async (string eventId, CreateBookingRequest request, HttpRequest http, BookingProcessor processor) =>
    {
        var key = http.Headers["Idempotency-Key"].ToString();
        if (!Text.IsValid(key) || key.Length > 512)
            return Results.BadRequest(new { error = "invalid_idempotency_key" });
        if (!Text.IsValid(request.CustomerId))
            return Results.BadRequest(new { error = "invalid_customer_id" });

        var booking = await processor.BookAsync(key, eventId, request.CustomerId!);

        return booking.Status switch
        {
            BookingStatus.Confirmed => Results.Json(
                new
                {
                    bookingId = booking.Id,
                    eventId = booking.EventId,
                    customerId = booking.CustomerId,
                    status = "confirmed"
                },
                statusCode: StatusCodes.Status201Created),
            BookingStatus.SoldOut => Results.Conflict(new { error = "sold_out" }),
            BookingStatus.Declined => Results.Json(
                new { error = "payment_declined" }, statusCode: StatusCodes.Status402PaymentRequired),
            BookingStatus.EventNotFound => Results.NotFound(new { error = "event_not_found" }),
            // Still pending: the payment outcome is not known yet.
            _ => Results.Json(
                new { error = "booking_not_completed" }, statusCode: StatusCodes.Status503ServiceUnavailable)
        };
    });

app.Run();

internal sealed record CreateEventRequest(string? Name, int? Capacity, long? PriceCents);

internal sealed record CreateBookingRequest(string? CustomerId);

internal static class Text
{
    // PostgreSQL cannot store NUL characters in text.
    public static bool IsValid(string? value) => !string.IsNullOrWhiteSpace(value) && !value.Contains('\0');
}
