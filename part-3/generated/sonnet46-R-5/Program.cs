using BookingService;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

var connString = builder.Configuration.GetConnectionString("Postgres")
    ?? throw new InvalidOperationException("Missing ConnectionStrings:Postgres");
var paymentsBaseUrl = builder.Configuration["Payments:BaseUrl"]
    ?? throw new InvalidOperationException("Missing Payments:BaseUrl");

builder.Services.AddSingleton(new NpgsqlDataSourceBuilder(connString).Build());
builder.Services.AddHttpClient<PaymentClient>(client =>
    client.BaseAddress = new Uri(paymentsBaseUrl.TrimEnd('/') + "/"));

builder.Services.ConfigureHttpJsonOptions(o =>
    o.SerializerOptions.PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase);

var app = builder.Build();

await Schema.CreateAsync(app.Services.GetRequiredService<NpgsqlDataSource>());

app.MapPost("/events", EventsEndpoints.CreateEvent);
app.MapGet("/events/{eventId}", EventsEndpoints.GetEvent);
app.MapPost("/events/{eventId}/bookings", BookingsEndpoints.CreateBooking);

app.Run();
