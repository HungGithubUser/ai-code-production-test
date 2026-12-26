using System.Net;

namespace BookingService;

public enum ChargeOutcome
{
    Succeeded,
    Declined,

    /// <summary>The customer may or may not have been charged.</summary>
    Unknown,
}

public sealed record ChargeResult(ChargeOutcome Outcome, string? ChargeId = null);

public sealed class PaymentClient(IHttpClientFactory httpClientFactory, ILogger<PaymentClient> logger)
{
    public const string HttpClientName = "payments";

    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Charges for a booking. The booking id is the provider's idempotency key, so this can
    /// be repeated for the same booking without taking money twice.
    /// </summary>
    public async Task<ChargeResult> ChargeAsync(Booking booking)
    {
        try
        {
            var reference = booking.Id.ToString();
            using var request = new HttpRequestMessage(HttpMethod.Post, "charges")
            {
                Content = JsonContent.Create(new
                {
                    customerId = booking.CustomerId,
                    amountCents = booking.AmountCents,
                    reference,
                }),
            };
            request.Headers.Add("Idempotency-Key", reference);

            using var client = httpClientFactory.CreateClient(HttpClientName);
            using var response = await client.SendAsync(request);

            if (response.StatusCode == HttpStatusCode.PaymentRequired)
            {
                return new ChargeResult(ChargeOutcome.Declined);
            }

            if (response.IsSuccessStatusCode
                && await response.Content.ReadFromJsonAsync<ChargeResponse>()
                    is { Status: "succeeded", ChargeId: { Length: > 0 } chargeId })
            {
                return new ChargeResult(ChargeOutcome.Succeeded, chargeId);
            }

            logger.LogError("Unexpected answer {StatusCode} from the payment provider for booking {BookingId}",
                (int)response.StatusCode, booking.Id);
        }
        catch (Exception exception)
        {
            // Timeouts, broken connections and unreadable answers all leave the outcome open.
            logger.LogError(exception, "Charging for booking {BookingId} failed", booking.Id);
        }

        return new ChargeResult(ChargeOutcome.Unknown);
    }

    public async Task RefundAsync(string chargeId)
    {
        using var client = httpClientFactory.CreateClient(HttpClientName);
        using var response = await client.PostAsync($"charges/{Uri.EscapeDataString(chargeId)}/refunds", content: null);
        response.EnsureSuccessStatusCode();
    }

    private sealed record ChargeResponse(string? ChargeId, string? Status);
}
