using System.Net;

namespace BookingService;

public enum ChargeOutcome { Succeeded, Declined, Unknown }

public record Charge(string ChargeId, string Status);

public class PaymentProvider(HttpClient http, ILogger<PaymentProvider> logger)
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Safe to repeat: the booking id is the provider's idempotency key, so the customer is charged
    /// at most once per booking. Anything other than a clear yes or no is reported as Unknown.
    /// </summary>
    public async Task<ChargeOutcome> ChargeAsync(Guid bookingId, string customerId, long amountCents)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "charges")
            {
                Content = JsonContent.Create(new { customerId, amountCents, reference = bookingId.ToString() })
            };
            request.Headers.Add("Idempotency-Key", bookingId.ToString());

            using var response = await http.SendAsync(request);
            if (response.StatusCode == HttpStatusCode.PaymentRequired)
                return ChargeOutcome.Declined;

            if (response.StatusCode == HttpStatusCode.Created
                && (await response.Content.ReadFromJsonAsync<Charge>())?.Status == "succeeded")
                return ChargeOutcome.Succeeded;

            logger.LogWarning("Unexpected answer {Status} when charging booking {BookingId}",
                (int)response.StatusCode, bookingId);
            return ChargeOutcome.Unknown;
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Charge for booking {BookingId} has an unknown outcome", bookingId);
            return ChargeOutcome.Unknown;
        }
    }

    public async Task RefundAllAsync(Guid bookingId)
    {
        var list = await http.GetFromJsonAsync<ChargeList>($"charges?reference={bookingId}")
            ?? throw new InvalidOperationException("The payment provider returned no charge list.");

        foreach (var charge in list.Charges.Where(c => c.Status == "succeeded"))
        {
            using var response = await http.PostAsync(
                $"charges/{Uri.EscapeDataString(charge.ChargeId)}/refunds", null);
            response.EnsureSuccessStatusCode();
            logger.LogWarning("Refunded charge {ChargeId} of declined booking {BookingId}", charge.ChargeId, bookingId);
        }
    }

    private record ChargeList(List<Charge> Charges);
}
