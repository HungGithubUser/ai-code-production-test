using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace BookingService;

public enum ChargeOutcome
{
    Succeeded,
    Declined,

    /// <summary>The customer may or may not have been charged.</summary>
    Unknown
}

public sealed record ChargeResult(ChargeOutcome Outcome, string? ChargeId = null);

public sealed class PaymentClient
{
    private readonly HttpClient _http;
    private readonly ILogger<PaymentClient> _logger;

    public PaymentClient(string baseUrl, ILogger<PaymentClient> logger)
    {
        _logger = logger;
        _http = new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(2) })
        {
            BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/"),
            // Must stay well below the booking lease in BookingStore.
            Timeout = TimeSpan.FromSeconds(10)
        };
    }

    /// <summary>
    /// Safe to repeat: the booking id is the provider's idempotency key, so one booking is charged at most once.
    /// </summary>
    public async Task<ChargeResult> ChargeAsync(Guid bookingId, string customerId, long amountCents)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "charges")
            {
                Content = JsonContent.Create(new { customerId, amountCents, reference = bookingId.ToString() })
            };
            request.Headers.Add("Idempotency-Key", bookingId.ToString());

            using var response = await _http.SendAsync(request);

            if (response.StatusCode == HttpStatusCode.PaymentRequired)
            {
                return new ChargeResult(ChargeOutcome.Declined);
            }

            if (response.StatusCode == HttpStatusCode.Created)
            {
                var charge = await response.Content.ReadFromJsonAsync<ChargeResponse>();
                if (charge is { Status: "succeeded", ChargeId: not null })
                {
                    return new ChargeResult(ChargeOutcome.Succeeded, charge.ChargeId);
                }
            }

            _logger.LogWarning("Unexpected charge response {StatusCode} for booking {BookingId}",
                (int)response.StatusCode, bookingId);
        }
        catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException
                                              or JsonException or IOException)
        {
            _logger.LogWarning(exception, "Charge for booking {BookingId} has an unknown outcome", bookingId);
        }

        return new ChargeResult(ChargeOutcome.Unknown);
    }

    public async Task RefundAsync(string chargeId)
    {
        using var response = await _http.PostAsync($"charges/{Uri.EscapeDataString(chargeId)}/refunds", null);
        response.EnsureSuccessStatusCode();
    }

    private sealed record ChargeResponse(string? ChargeId, string? Status);
}
