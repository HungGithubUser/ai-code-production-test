using Npgsql;

var builder = WebApplication.CreateBuilder(args);

builder.Services.ConfigureHttpJsonOptions(opts =>
{
    opts.SerializerOptions.PropertyNameCaseInsensitive = true;
    opts.SerializerOptions.PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase;
});

var connStr = builder.Configuration.GetConnectionString("Postgres")
    ?? throw new InvalidOperationException("ConnectionStrings:Postgres is required");

var dataSource = new NpgsqlDataSourceBuilder(connStr).Build();
builder.Services.AddSingleton(dataSource);

builder.Services.AddHttpClient("payments", (sp, client) =>
{
    var baseUrl = sp.GetRequiredService<IConfiguration>()["Payments:BaseUrl"]
        ?? throw new InvalidOperationException("Payments:BaseUrl is required");
    if (!baseUrl.EndsWith('/')) baseUrl += "/";
    client.BaseAddress = new Uri(baseUrl);
});

builder.Services.AddSingleton<PaymentClient>();

var app = builder.Build();

await DatabaseInit.InitializeAsync(app.Services.GetRequiredService<NpgsqlDataSource>());

app.MapPost("/events", EventEndpoints.Create);
app.MapGet("/events/{eventId}", EventEndpoints.GetById);
app.MapPost("/events/{eventId}/bookings", BookingEndpoints.Create);

app.Run();
