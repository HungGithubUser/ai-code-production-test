namespace BookingService;

using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Serialization;

public class PaymentClient(HttpClient http)
{
    public async Task<ChargeOutcome> ChargeAsync(
        string customerId, int amountCents, string reference, string idempotencyKey)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "charges")
        {
            Content = JsonContent.Create(new { customerId, amountCents, reference })
        };
        req.Headers.Add("Idempotency-Key", idempotencyKey);

        HttpResponseMessage res = await http.SendAsync(req);

        if (res.StatusCode == HttpStatusCode.Created)
        {
            var body = await res.Content.ReadFromJsonAsync<ChargeBody>()
                ?? throw new PaymentException("Empty charge response body");
            return new ChargeOutcome(true, body.ChargeId);
        }

        if (res.StatusCode == HttpStatusCode.PaymentRequired)
            return new ChargeOutcome(false, null);

        throw new PaymentException($"Unexpected payment status: {(int)res.StatusCode}");
    }

    public async Task RefundAsync(string chargeId)
    {
        using var res = await http.PostAsync($"charges/{Uri.EscapeDataString(chargeId)}/refunds", null);
        if (!res.IsSuccessStatusCode)
            throw new PaymentException($"Refund failed: {(int)res.StatusCode}");
    }
}

public record ChargeOutcome(bool Succeeded, string? ChargeId);

public record ChargeBody(
    [property: JsonPropertyName("chargeId")] string ChargeId,
    [property: JsonPropertyName("status")]   string Status);

public class PaymentException(string message) : Exception(message);
