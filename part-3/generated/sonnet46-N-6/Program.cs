using Dapper;
using Npgsql;
using BookingService;

// Make Dapper map snake_case column names (e.g. event_id) to PascalCase properties (EventId).
DefaultTypeMap.MatchNamesWithUnderscores = true;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddSingleton(_ =>
    NpgsqlDataSource.Create(builder.Configuration.GetConnectionString("Postgres")!));

builder.Services.AddHttpClient<PaymentClient>((_, client) =>
{
    var baseUrl = builder.Configuration["Payments:BaseUrl"]!;
    if (!baseUrl.EndsWith('/')) baseUrl += '/';
    client.BaseAddress = new Uri(baseUrl);
});

var app = builder.Build();

await SchemaInitializer.InitializeAsync(
    app.Services.GetRequiredService<NpgsqlDataSource>());

app.MapPost("/events", EventsApi.CreateEvent);
app.MapGet("/events/{eventId}", EventsApi.GetEvent);
app.MapPost("/events/{eventId}/bookings", BookingsApi.CreateBooking);

app.Run();
