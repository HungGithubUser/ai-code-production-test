using BookingService;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("Postgres")
    ?? throw new InvalidOperationException("ConnectionStrings:Postgres is required");

var paymentsBaseUrl = builder.Configuration["Payments:BaseUrl"]
    ?? throw new InvalidOperationException("Payments:BaseUrl is required");

var dataSource = new NpgsqlDataSourceBuilder(connectionString).Build();
builder.Services.AddSingleton(dataSource);

builder.Services.AddHttpClient<PaymentClient>(client =>
{
    client.BaseAddress = new Uri(paymentsBaseUrl.TrimEnd('/') + "/");
});

var app = builder.Build();

await DatabaseInitializer.InitializeAsync(app.Services.GetRequiredService<NpgsqlDataSource>());

app.MapPost("/events",                        Handlers.CreateEvent);
app.MapGet("/events/{eventId}",               Handlers.GetEvent);
app.MapPost("/events/{eventId}/bookings",     Handlers.CreateBooking);

app.Run();
