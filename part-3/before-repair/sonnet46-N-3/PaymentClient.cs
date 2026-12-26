namespace BookingService;

using System.Net.Http.Json;
using System.Text.Json;

class PaymentClient(HttpClient http)
{
    static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    public async Task<ChargeResult> ChargeAsync(
        string customerId, int amountCents, string reference, string idempotencyKey)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "charges")
        {
            Content = JsonContent.Create(
                new { customerId, amountCents, reference },
                options: JsonOpts),
        };
        req.Headers.Add("Idempotency-Key", idempotencyKey);

        HttpResponseMessage resp;
        try { resp = await http.SendAsync(req); }
        catch (Exception ex) { throw new PaymentException($"Payment provider unreachable: {ex.Message}"); }

        using (resp)
        {
            if ((int)resp.StatusCode == 201)
            {
                var body = await resp.Content.ReadFromJsonAsync<ChargeResponse>(JsonOpts)
                    ?? throw new PaymentException("Empty response body from payment provider");
                return ChargeResult.Succeeded(body.ChargeId);
            }

            if ((int)resp.StatusCode == 402)
                return ChargeResult.Declined();

            throw new PaymentException($"Payment provider returned unexpected status {(int)resp.StatusCode}");
        }
    }

    public async Task RefundAsync(string chargeId)
    {
        HttpResponseMessage resp;
        try { resp = await http.PostAsync($"charges/{chargeId}/refunds", null); }
        catch (Exception ex) { throw new PaymentException($"Refund request failed: {ex.Message}"); }

        using (resp)
        {
            if (!resp.IsSuccessStatusCode)
                throw new PaymentException($"Refund failed with status {(int)resp.StatusCode}");
        }
    }

    record ChargeResponse(string ChargeId, string Status);
}

record ChargeResult(bool IsSuccess, bool IsDeclined, string? ChargeId)
{
    public static ChargeResult Succeeded(string chargeId) => new(true, false, chargeId);
    public static ChargeResult Declined() => new(false, true, null);
}

class PaymentException(string message) : Exception(message);
