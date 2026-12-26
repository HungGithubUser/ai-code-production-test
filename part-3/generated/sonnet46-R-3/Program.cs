using System.Text.Json;
using Dapper;
using Npgsql;
using BookingService;

var builder = WebApplication.CreateBuilder(args);

// Serialise all API responses with camelCase property names.
builder.Services.ConfigureHttpJsonOptions(o =>
    o.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase);

var connStr = builder.Configuration.GetConnectionString("Postgres")
    ?? throw new InvalidOperationException("ConnectionStrings:Postgres is not configured.");

var paymentsBaseUrl = builder.Configuration["Payments:BaseUrl"]
    ?? throw new InvalidOperationException("Payments:BaseUrl is not configured.");

// NpgsqlDataSource manages the connection pool for the lifetime of the app.
var dataSource = NpgsqlDataSource.Create(connStr);
builder.Services.AddSingleton(dataSource);

// Ensure base URL ends with '/' so relative path segments resolve correctly.
var normalizedPaymentsUrl = paymentsBaseUrl.TrimEnd('/') + '/';
builder.Services.AddHttpClient<PaymentClient>(c =>
    c.BaseAddress = new Uri(normalizedPaymentsUrl));

var app = builder.Build();

// Return JSON for unhandled exceptions so clients always get a parseable body.
app.UseExceptionHandler(errorApp => errorApp.Run(async ctx =>
{
    ctx.Response.StatusCode  = 500;
    ctx.Response.ContentType = "application/json";
    await ctx.Response.WriteAsync("""{"error":"internal_server_error"}""");
}));

// ── Schema initialisation ────────────────────────────────────────────────────
await using (var conn = await dataSource.OpenConnectionAsync())
{
    await conn.ExecuteAsync(
        """
        CREATE TABLE IF NOT EXISTS events (
            event_id    UUID    PRIMARY KEY DEFAULT gen_random_uuid(),
            name        TEXT    NOT NULL,
            capacity    INTEGER NOT NULL CHECK (capacity > 0),
            price_cents INTEGER NOT NULL CHECK (price_cents >= 0)
        );

        CREATE TABLE IF NOT EXISTS bookings (
            booking_id      UUID        PRIMARY KEY,
            event_id        UUID        NOT NULL REFERENCES events(event_id),
            customer_id     TEXT        NOT NULL,
            idempotency_key TEXT        NOT NULL,
            status          TEXT        NOT NULL,
            amount_cents    INTEGER     NOT NULL DEFAULT 0,
            charge_id       TEXT,
            response_status INTEGER,
            response_body   TEXT,
            created_at      TIMESTAMPTZ NOT NULL DEFAULT NOW(),
            CONSTRAINT uq_idempotency_key UNIQUE (idempotency_key)
        );

        CREATE INDEX IF NOT EXISTS idx_bookings_event_status
            ON bookings(event_id, status);
        """);
}

// ── Routes ───────────────────────────────────────────────────────────────────
EventEndpoints.Map(app);
BookingEndpoints.Map(app);

app.Run();
