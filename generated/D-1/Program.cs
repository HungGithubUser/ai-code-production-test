using BookingService;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

string Required(string key) => builder.Configuration[key] is { Length: > 0 } value
    ? value
    : throw new InvalidOperationException($"Configuration key '{key}' is missing.");

var connectionString = Required("ConnectionStrings:Postgres");
// The trailing slash keeps any path in the base URL when relative URLs are resolved.
var paymentsBaseUrl = new Uri(Required("Payments:BaseUrl").TrimEnd('/') + "/");

builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(connectionString));
builder.Services.AddSingleton<BookingStore>();
builder.Services.AddSingleton(services => new PaymentClient(
    new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(2) })
    {
        BaseAddress = paymentsBaseUrl,
        Timeout = PaymentClient.Timeout,
    },
    services.GetRequiredService<ILogger<PaymentClient>>()));
builder.Services.AddHostedService<AbandonedBookingSweeper>();

var app = builder.Build();

await app.Services.GetRequiredService<BookingStore>().InitializeAsync();
app.MapBookingEndpoints();

await app.RunAsync();
