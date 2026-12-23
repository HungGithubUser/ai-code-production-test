using BookingService;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

string Required(string key) =>
    builder.Configuration[key] is { Length: > 0 } value
        ? value
        : throw new InvalidOperationException($"Configuration key '{key}' is missing.");

builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(Required("ConnectionStrings:Postgres")));
builder.Services.AddSingleton<BookingStore>();
builder.Services.AddHttpClient<PaymentClient>(client =>
{
    client.BaseAddress = new Uri(Required("Payments:BaseUrl").TrimEnd('/') + "/");
    client.Timeout = PaymentClient.AttemptTimeout;
});
builder.Services.AddTransient<BookingProcessor>();
builder.Services.AddHostedService<Reconciler>();

var app = builder.Build();

await app.Services.GetRequiredService<BookingStore>().CreateSchemaAsync();

app.MapBookingApi();

app.Run();
