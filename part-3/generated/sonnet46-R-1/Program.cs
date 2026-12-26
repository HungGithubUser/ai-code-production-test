using BookingService;
using Dapper;
using Npgsql;

DefaultTypeMap.MatchNamesWithUnderscores = true;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddSingleton<NpgsqlDataSource>(sp =>
{
    var cs = sp.GetRequiredService<IConfiguration>().GetConnectionString("Postgres")
        ?? throw new InvalidOperationException("Missing ConnectionStrings:Postgres");
    return NpgsqlDataSource.Create(cs);
});

builder.Services.AddHttpClient<PaymentClient>((sp, client) =>
{
    var baseUrl = sp.GetRequiredService<IConfiguration>()["Payments:BaseUrl"]
        ?? throw new InvalidOperationException("Missing Payments:BaseUrl");
    client.BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/");
});

var app = builder.Build();

await SchemaInitializer.InitializeAsync(app.Services.GetRequiredService<NpgsqlDataSource>());

app.MapPost("/events", EventEndpoints.CreateEvent);
app.MapGet("/events/{eventId}", EventEndpoints.GetEvent);
app.MapPost("/events/{eventId}/bookings", BookingEndpoints.CreateBooking);

app.Run();
