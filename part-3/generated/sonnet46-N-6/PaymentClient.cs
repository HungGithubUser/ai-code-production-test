using System.Net.Http.Json;

namespace BookingService;

public class PaymentClient(HttpClient http)
{
    public async Task<ChargeResult> ChargeAsync(
        string customerId, int amountCents, string reference, string idempotencyKey)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "charges");
        req.Content = JsonContent.Create(new ChargeApiRequest(customerId, amountCents, reference));
        req.Headers.TryAddWithoutValidation("Idempotency-Key", idempotencyKey);

        var resp = await http.SendAsync(req);

        if ((int)resp.StatusCode == 201)
        {
            var body = await resp.Content.ReadFromJsonAsync<ChargeApiResponse>();
            return new ChargeResult(true, body!.ChargeId);
        }

        if ((int)resp.StatusCode == 402)
            return new ChargeResult(false, null);

        throw new PaymentProviderException($"Payment provider returned {(int)resp.StatusCode}");
    }

    public async Task<IReadOnlyList<ChargeInfo>> GetChargesByReferenceAsync(string reference)
    {
        var resp = await http.GetAsync($"charges?reference={Uri.EscapeDataString(reference)}");
        resp.EnsureSuccessStatusCode();
        var body = await resp.Content.ReadFromJsonAsync<ChargesApiResponse>();
        return body?.Charges ?? [];
    }
}
