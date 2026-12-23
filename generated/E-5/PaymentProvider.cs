using System.Net;
using System.Net.Http.Json;

namespace BookingService;

public enum ChargeResult { Succeeded, Declined, Unknown }

public sealed record ChargeOutcome(ChargeResult Result, string? ChargeId = null);

public sealed record Charge(string ChargeId, string CustomerId, int AmountCents, string Reference, string Status);

/// <summary>
/// Client for the payment provider. It never throws for a failed call: anything that is not a clear
/// answer is reported as unknown. Calls take no cancellation token on purpose, so that a disconnecting
/// caller cannot abandon a payment halfway.
/// </summary>
public sealed class PaymentProvider : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private readonly HttpClient _http;
    private readonly ILogger<PaymentProvider> _logger;

    public PaymentProvider(IConfiguration configuration, ILogger<PaymentProvider> logger)
    {
        var baseUrl = configuration["Payments:BaseUrl"]
            ?? throw new InvalidOperationException("Configuration key Payments:BaseUrl is missing.");
        _logger = logger;
        _http = new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) })
        {
            BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/"),
            Timeout = Timeout,
        };
    }

    public async Task<ChargeOutcome> ChargeAsync(Booking booking)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "charges")
            {
                Content = JsonContent.Create(new
                {
                    customerId = booking.CustomerId,
                    amountCents = booking.AmountCents,
                    reference = Reference(booking.Id),
                }),
            };
            // Derived from the saved booking, so every retry from every instance sends the same key.
            request.Headers.Add("Idempotency-Key", $"booking-{booking.Id}");

            using var response = await _http.SendAsync(request);
            if (response.StatusCode == HttpStatusCode.PaymentRequired)
            {
                return new ChargeOutcome(ChargeResult.Declined);
            }
            if (response.StatusCode == HttpStatusCode.Created)
            {
                var body = await response.Content.ReadFromJsonAsync<ChargeResponse>();
                if (body is { ChargeId: not null, Status: "succeeded" })
                {
                    return new ChargeOutcome(ChargeResult.Succeeded, body.ChargeId);
                }
            }
            _logger.LogWarning("Unclear answer {Status} charging booking {BookingId}", (int)response.StatusCode, booking.Id);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Charge call failed for booking {BookingId}", booking.Id);
        }
        return new ChargeOutcome(ChargeResult.Unknown);
    }

    /// <summary>Returns the charges made for a booking, or null when the provider could not tell.</summary>
    public async Task<IReadOnlyList<Charge>?> FindChargesAsync(Guid bookingId)
    {
        var reference = Reference(bookingId);
        try
        {
            var body = await _http.GetFromJsonAsync<ChargeList>($"charges?reference={Uri.EscapeDataString(reference)}");
            return body?.Charges?.Where(charge => charge.Reference == reference).ToList();
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Charge lookup failed for booking {BookingId}", bookingId);
            return null;
        }
    }

    /// <summary>
    /// The provider takes no idempotency key for refunds. Callers must look up the charge first and only
    /// refund one that is still "succeeded".
    /// </summary>
    public async Task<bool> RefundAsync(string chargeId)
    {
        try
        {
            using var response = await _http.PostAsync($"charges/{Uri.EscapeDataString(chargeId)}/refunds", null);
            if (response.StatusCode == HttpStatusCode.Created)
            {
                return true;
            }
            _logger.LogWarning("Unclear answer {Status} refunding charge {ChargeId}", (int)response.StatusCode, chargeId);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Refund call failed for charge {ChargeId}", chargeId);
        }
        return false;
    }

    public void Dispose() => _http.Dispose();

    private static string Reference(Guid bookingId) => bookingId.ToString();

    private sealed record ChargeResponse(string? ChargeId, string? Status);

    private sealed record ChargeList(List<Charge>? Charges);
}
