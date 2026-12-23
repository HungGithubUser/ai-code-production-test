using System.Net;

namespace BookingService;

public enum ChargeResult { Succeeded, Declined, Unknown }

public record Charge(string ChargeId, string Status);

public class PaymentClient(HttpClient http, ILogger<PaymentClient> logger)
{
    public static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(10);

    private const int MaxAttempts = 2;

    private record ChargeRequest(string CustomerId, int AmountCents, string Reference);

    private record ChargeList(List<Charge> Charges);

    /// <summary>
    /// Charges the customer. The booking id is both the provider's idempotency key, which makes
    /// retrying safe, and the reference, which lets the reconciler find the charge later.
    /// </summary>
    public async Task<ChargeResult> ChargeAsync(Guid bookingId, string customerId, int amountCents)
    {
        var reference = bookingId.ToString("N");
        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, "charges")
                {
                    Content = JsonContent.Create(new ChargeRequest(customerId, amountCents, reference))
                };
                request.Headers.Add("Idempotency-Key", reference);

                using var response = await http.SendAsync(request);
                if (response.StatusCode == HttpStatusCode.PaymentRequired)
                {
                    return ChargeResult.Declined;
                }

                if (response.StatusCode == HttpStatusCode.Created)
                {
                    var charge = await response.Content.ReadFromJsonAsync<Charge>();
                    if (charge?.Status == "succeeded")
                    {
                        return ChargeResult.Succeeded;
                    }
                }

                logger.LogWarning("Unexpected payment response {Status} for booking {BookingId}",
                    (int)response.StatusCode, reference);
            }
            catch (Exception e)
            {
                logger.LogWarning(e, "Payment call failed for booking {BookingId}", reference);
            }

            if (attempt < MaxAttempts)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(500));
            }
        }

        return ChargeResult.Unknown;
    }

    public async Task<IReadOnlyList<Charge>> FindChargesAsync(Guid bookingId, CancellationToken ct)
    {
        var list = await http.GetFromJsonAsync<ChargeList>($"charges?reference={bookingId:N}", ct);
        return list?.Charges ?? throw new InvalidOperationException("Invalid charge list from payment provider.");
    }

    public async Task RefundAsync(string chargeId, CancellationToken ct)
    {
        using var response = await http.PostAsync(
            $"charges/{Uri.EscapeDataString(chargeId)}/refunds", content: null, ct);
        response.EnsureSuccessStatusCode();
    }
}
