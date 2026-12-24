using BookingService;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("Postgres")
    ?? throw new InvalidOperationException("ConnectionStrings:Postgres is not configured.");
var paymentsUrl = builder.Configuration["Payments:BaseUrl"]
    ?? throw new InvalidOperationException("Payments:BaseUrl is not configured.");

builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(connectionString));
builder.Services.AddHttpClient(PaymentClient.HttpClientName, client =>
{
    // The trailing slash keeps any path in the base URL when relative paths are resolved.
    client.BaseAddress = new Uri(paymentsUrl.TrimEnd('/') + "/");
    client.Timeout = TimeSpan.FromSeconds(10);
});
builder.Services.AddSingleton<BookingStore>();
builder.Services.AddSingleton<PaymentClient>();
builder.Services.AddSingleton<BookingProcessor>();
builder.Services.AddHostedService<Reconciler>();

var app = builder.Build();

await app.Services.GetRequiredService<BookingStore>().InitializeAsync();

app.MapBookingEndpoints();

app.Run();
