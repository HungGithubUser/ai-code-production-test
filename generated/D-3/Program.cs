using BookingService;
using Microsoft.AspNetCore.Mvc;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("Postgres")
    ?? throw new InvalidOperationException("ConnectionStrings:Postgres is not configured.");
var paymentsBaseUrl = builder.Configuration["Payments:BaseUrl"]
    ?? throw new InvalidOperationException("Payments:BaseUrl is not configured.");

builder.Services.AddSingleton(NpgsqlDataSource.Create(connectionString));
builder.Services.AddSingleton<BookingStore>();
builder.Services.AddHttpClient<PaymentClient>(client =>
{
    // The trailing slash keeps any path prefix in the configured base URL.
    client.BaseAddress = new Uri(paymentsBaseUrl.TrimEnd('/') + "/");
    client.Timeout = TimeSpan.FromSeconds(10);
});
builder.Services.AddTransient<BookingProcessor>();
builder.Services.AddHostedService<Reconciler>();

var app = builder.Build();

await app.Services.GetRequiredService<BookingStore>().CreateSchemaAsync();

app.MapPost("/events", async Task<IResult> (CreateEventRequest? request, BookingStore store) =>
{
    if (request is not { Name: not null, Capacity: >= 0, PriceCents: >= 0 }
        || string.IsNullOrWhiteSpace(request.Name) || request.Name.Contains('\0'))
    {
        return Results.BadRequest(new ErrorResponse("invalid_request"));
    }

    var id = await store.CreateEventAsync(request.Name, request.Capacity.Value, request.PriceCents.Value);
    return Results.Created($"/events/{id}", new CreateEventResponse(id.ToString()));
});

app.MapGet("/events/{eventId}", async Task<IResult> (string eventId, BookingStore store) =>
{
    if (!Guid.TryParse(eventId, out var id))
    {
        return Results.NotFound();
    }

    var found = await store.GetEventAsync(id);
    return found is null ? Results.NotFound() : Results.Ok(found);
});

app.MapPost("/events/{eventId}/bookings", async Task<IResult> (
    string eventId,
    [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
    BookingRequest? request,
    BookingProcessor processor) =>
{
    if (!IsValid(idempotencyKey) || !IsValid(request?.CustomerId))
    {
        return Results.BadRequest(new ErrorResponse("invalid_request"));
    }

    if (!Guid.TryParse(eventId, out var id))
    {
        return Results.NotFound();
    }

    return await processor.BookAsync(id, request!.CustomerId!, idempotencyKey!);
});

app.Run();

// The length limit keeps the values within what a PostgreSQL index entry can hold.
static bool IsValid(string? value) =>
    !string.IsNullOrWhiteSpace(value) && value.Length <= 500 && !value.Contains('\0');

namespace BookingService
{
    public record CreateEventRequest(string? Name, int? Capacity, long? PriceCents);
    public record CreateEventResponse(string EventId);
    public record EventResponse(string EventId, string Name, int Capacity, long PriceCents, long SeatsBooked);
    public record BookingRequest(string? CustomerId);
    public record BookingResponse(string BookingId, string EventId, string CustomerId, string Status);
    public record ErrorResponse(string Error);
}
