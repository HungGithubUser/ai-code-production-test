using Npgsql;
using BookingService;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddSingleton(_ =>
{
    var cs = builder.Configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException("ConnectionStrings:Postgres is required");
    return NpgsqlDataSource.Create(cs);
});

builder.Services.AddHttpClient<BookingService.PaymentClient>((_, http) =>
{
    var baseUrl = builder.Configuration["Payments:BaseUrl"]
        ?? throw new InvalidOperationException("Payments:BaseUrl is required");
    http.BaseAddress = new Uri(baseUrl.TrimEnd('/') + '/');
});

var app = builder.Build();

await BookingService.Schema.InitializeAsync(app.Services.GetRequiredService<NpgsqlDataSource>());

app.MapEventEndpoints();
app.MapBookingEndpoints();

app.Run();
