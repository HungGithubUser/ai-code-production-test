using BookingService;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("Postgres")
    ?? throw new InvalidOperationException("Configuration key 'ConnectionStrings:Postgres' is missing.");

var paymentsBaseUrl = builder.Configuration["Payments:BaseUrl"];
if (!Uri.TryCreate(paymentsBaseUrl, UriKind.Absolute, out var paymentsUri))
{
    throw new InvalidOperationException("Configuration key 'Payments:BaseUrl' must be an absolute URL.");
}

builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(connectionString));
builder.Services.AddSingleton<BookingStore>();
builder.Services.AddHttpClient<PaymentClient>(client =>
{
    client.BaseAddress = new Uri(paymentsUri.ToString().TrimEnd('/') + "/");
    client.Timeout = TimeSpan.FromSeconds(10);
});
builder.Services.AddScoped<BookingWorkflow>();
builder.Services.AddHostedService<PendingBookingReconciler>();

var app = builder.Build();

// Creates the schema if missing. Safe with several instances starting at once (advisory lock).
await app.Services.GetRequiredService<BookingStore>().InitializeAsync(CancellationToken.None);

app.MapPost("/events", async (CreateEventRequest? request, BookingStore store, CancellationToken ct) =>
{
    if (request is null
        || string.IsNullOrWhiteSpace(request.Name)
        || request.Capacity is not > 0
        || request.PriceCents is not > 0)
    {
        return Results.BadRequest(new ErrorResponse("invalid_request"));
    }

    var eventId = Guid.NewGuid();
    await store.InsertEventAsync(eventId, request.Name, request.Capacity.Value, request.PriceCents.Value, ct);
    return Results.Json(new CreateEventResponse(eventId.ToString()), statusCode: StatusCodes.Status201Created);
});

app.MapGet("/events/{eventId}", async (string eventId, BookingStore store, CancellationToken ct) =>
{
    if (!Guid.TryParse(eventId, out var id))
    {
        return Results.NotFound();
    }

    var view = await store.GetEventAsync(id, ct);
    return view is null ? Results.NotFound() : Results.Ok(view);
});

app.MapPost("/events/{eventId}/bookings", async (
    string eventId,
    HttpRequest http,
    BookingRequest? request,
    BookingWorkflow workflow,
    CancellationToken ct) =>
{
    var idempotencyKey = http.Headers["Idempotency-Key"].ToString();
    if (string.IsNullOrWhiteSpace(idempotencyKey) || idempotencyKey.Length > 255)
    {
        return Results.Json(new ErrorResponse("idempotency_key_required"), statusCode: StatusCodes.Status400BadRequest);
    }

    if (request is null || string.IsNullOrWhiteSpace(request.CustomerId))
    {
        return Results.Json(new ErrorResponse("customer_id_required"), statusCode: StatusCodes.Status400BadRequest);
    }

    if (!Guid.TryParse(eventId, out var id))
    {
        return Results.NotFound();
    }

    var result = await workflow.BookAsync(id, idempotencyKey, request.CustomerId, ct);
    return result.Outcome switch
    {
        BookingOutcome.Confirmed => Results.Json(
            new BookingResponse(
                result.Booking!.BookingId.ToString(),
                result.Booking.EventId.ToString(),
                result.Booking.CustomerId,
                "confirmed"),
            statusCode: StatusCodes.Status201Created),
        BookingOutcome.SoldOut => Results.Json(new ErrorResponse("sold_out"), statusCode: StatusCodes.Status409Conflict),
        BookingOutcome.PaymentDeclined => Results.Json(new ErrorResponse("payment_declined"), statusCode: StatusCodes.Status402PaymentRequired),
        BookingOutcome.EventNotFound => Results.NotFound(),
        BookingOutcome.KeyReused => Results.Json(new ErrorResponse("idempotency_key_reused"), statusCode: StatusCodes.Status400BadRequest),
        _ => Results.Json(new ErrorResponse("booking_incomplete"), statusCode: StatusCodes.Status503ServiceUnavailable),
    };
});

app.Run();
