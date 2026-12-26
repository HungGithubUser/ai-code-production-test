using System.Net;
using System.Text.Json;

namespace BookingService;

class PaymentClient(IHttpClientFactory factory)
{
    static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };

    public async Task<(bool Succeeded, string? ChargeId)> ChargeAsync(
        string customerId, int amountCents, string reference, string idempotencyKey)
    {
        var client = factory.CreateClient("payments");
        var req = new HttpRequestMessage(HttpMethod.Post, "charges")
        {
            Content = JsonContent.Create(new { customerId, amountCents, reference })
        };
        req.Headers.Add("Idempotency-Key", idempotencyKey);

        var resp = await client.SendAsync(req);

        if (resp.StatusCode == HttpStatusCode.Created)
        {
            var body = await resp.Content.ReadFromJsonAsync<ChargeResponse>(JsonOpts);
            return (true, body!.ChargeId);
        }
        if (resp.StatusCode == HttpStatusCode.PaymentRequired)
            return (false, null);

        throw new HttpRequestException($"Payment provider returned unexpected status {resp.StatusCode}");
    }

    public async Task RefundAsync(string chargeId)
    {
        var client = factory.CreateClient("payments");
        var resp = await client.PostAsync($"charges/{chargeId}/refunds", null);
        if (!resp.IsSuccessStatusCode)
            throw new HttpRequestException($"Refund failed with status {resp.StatusCode}");
    }
}

record ChargeResponse(string ChargeId, string Status);
