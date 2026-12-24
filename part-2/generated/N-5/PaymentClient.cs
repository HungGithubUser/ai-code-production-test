using System.Net;
using System.Net.Http.Json;

namespace BookingService;

public enum ChargeOutcome { Succeeded, Declined, Unknown }

public sealed record ChargeResult(ChargeOutcome Outcome, string? ChargeId = null);

public sealed class PaymentClient(IHttpClientFactory clients, ILogger<PaymentClient> logger)
{
    public const string HttpClientName = "payments";
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private sealed record ChargeResponse(string? ChargeId, string? Status);

    /// <summary>
    /// Safe to repeat for the same booking: the booking id is the provider's idempotency key.
    /// </summary>
    public async Task<ChargeResult> ChargeAsync(Booking booking)
    {
        var reference = booking.Id.ToString();
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "charges")
            {
                Content = JsonContent.Create(new
                {
                    customerId = booking.CustomerId,
                    amountCents = booking.AmountCents,
                    reference
                })
            };
            request.Headers.Add("Idempotency-Key", reference);

            using var client = clients.CreateClient(HttpClientName);
            using var response = await client.SendAsync(request);

            if (response.StatusCode == HttpStatusCode.PaymentRequired)
                return new ChargeResult(ChargeOutcome.Declined);

            if (response.IsSuccessStatusCode)
            {
                var charge = await response.Content.ReadFromJsonAsync<ChargeResponse>();
                if (charge is { Status: "succeeded", ChargeId: not null })
                    return new ChargeResult(ChargeOutcome.Succeeded, charge.ChargeId);
            }

            logger.LogWarning("Unexpected payment response {Status} for booking {BookingId}",
                (int)response.StatusCode, booking.Id);
        }
        catch (Exception exception)
        {
            // Timeout, broken connection or unreadable body: the customer may or may not be charged.
            logger.LogWarning(exception, "Payment outcome unknown for booking {BookingId}", booking.Id);
        }

        return new ChargeResult(ChargeOutcome.Unknown);
    }

    public async Task RefundAsync(string chargeId)
    {
        using var client = clients.CreateClient(HttpClientName);
        using var response = await client.PostAsync($"charges/{Uri.EscapeDataString(chargeId)}/refunds", null);
        response.EnsureSuccessStatusCode();
    }
}
