using BookingService;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

// PostgreSQL data source (connection pooling is built into NpgsqlDataSource)
var connectionString = builder.Configuration.GetConnectionString("Postgres")
    ?? throw new InvalidOperationException("ConnectionStrings:Postgres is required");

var dataSource = NpgsqlDataSource.Create(connectionString);
builder.Services.AddSingleton(dataSource);

// Payment provider HTTP client
builder.Services.AddHttpClient("payments", (_, client) =>
{
    var baseUrl = builder.Configuration["Payments:BaseUrl"]
        ?? throw new InvalidOperationException("Payments:BaseUrl is required");
    client.BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/");
});

builder.Services.AddSingleton<PaymentClient>();

var app = builder.Build();

// Create tables if they don't exist (runs at startup; safe with two instances
// because CREATE TABLE IF NOT EXISTS is idempotent)
await Schema.CreateAsync(dataSource);

app.MapPost("/events",                        EventsEndpoints.CreateEvent);
app.MapGet( "/events/{eventId}",              EventsEndpoints.GetEvent);
app.MapPost("/events/{eventId}/bookings",     BookingsEndpoints.CreateBooking);

app.Run();
