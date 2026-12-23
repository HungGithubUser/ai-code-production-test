using BookingService;
using Microsoft.AspNetCore.Diagnostics;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

var postgres = builder.Configuration.GetConnectionString("Postgres")
    ?? throw new InvalidOperationException("ConnectionStrings:Postgres is not configured.");
var paymentsUrl = builder.Configuration["Payments:BaseUrl"]
    ?? throw new InvalidOperationException("Payments:BaseUrl is not configured.");

// Explicit timeouts (seconds) for database calls.
var connectionString = new NpgsqlConnectionStringBuilder(postgres) { Timeout = 5, CommandTimeout = 10 };
builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(connectionString.ConnectionString));

builder.Services.AddHttpClient<PaymentClient>(client =>
{
    client.BaseAddress = new Uri(paymentsUrl.TrimEnd('/') + "/");
    client.Timeout = Timing.PaymentTimeout;
});

builder.Services.AddSingleton<BookingStore>();
builder.Services.AddTransient<BookingProcessor>();
builder.Services.AddHostedService<Reconciler>();

var app = builder.Build();

// Unexpected failures mean "could not be completed"; bad input stays a 4xx.
app.UseExceptionHandler(handler => handler.Run(async context =>
{
    var error = context.Features.Get<IExceptionHandlerFeature>()?.Error;
    var status = error is BadHttpRequestException bad ? bad.StatusCode : StatusCodes.Status503ServiceUnavailable;
    context.Response.StatusCode = status;
    await context.Response.WriteAsJsonAsync(new { error = status < 500 ? "invalid_request" : "unavailable" });
}));

await Schema.CreateAsync(app.Services.GetRequiredService<NpgsqlDataSource>());

app.MapBookingApi();

app.Run();
