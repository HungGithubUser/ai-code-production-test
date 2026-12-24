using System.Net;

namespace BookingService;

public enum ChargeOutcome
{
    Succeeded,
    Declined,
    /// <summary>The customer may or may not have been charged.</summary>
    Unknown
}

public record ChargeResult(ChargeOutcome Outcome, string? ChargeId = null);

public class PaymentClient(HttpClient http, ILogger<PaymentClient> logger)
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// The booking id is the provider's idempotency key, so repeating this call for the same booking
    /// never takes money twice.
    /// </summary>
    public async Task<ChargeResult> ChargeAsync(Booking booking)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "charges")
            {
                Content = JsonContent.Create(new
                {
                    customerId = booking.CustomerId,
                    amountCents = booking.AmountCents,
                    reference = booking.Id
                })
            };
            request.Headers.Add("Idempotency-Key", booking.Id);

            using var response = await http.SendAsync(request);

            if (response.StatusCode == HttpStatusCode.PaymentRequired)
                return new ChargeResult(ChargeOutcome.Declined);

            if (response.IsSuccessStatusCode)
            {
                var charge = await response.Content.ReadFromJsonAsync<Charge>();
                if (charge is { Status: "succeeded", ChargeId.Length: > 0 })
                    return new ChargeResult(ChargeOutcome.Succeeded, charge.ChargeId);
            }

            logger.LogWarning("Unexpected answer {StatusCode} when charging booking {BookingId}",
                (int)response.StatusCode, booking.Id);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Charging booking {BookingId} failed", booking.Id);
        }

        return new ChargeResult(ChargeOutcome.Unknown);
    }

    public async Task RefundAsync(string chargeId)
    {
        using var response = await http.PostAsync($"charges/{Uri.EscapeDataString(chargeId)}/refunds", null);
        response.EnsureSuccessStatusCode();
    }

    private record Charge(string? ChargeId, string? Status);
}
