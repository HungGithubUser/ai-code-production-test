using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Serialization;

namespace BookingService;

class PaymentClient(HttpClient http)
{
    public async Task<ChargeResult> ChargeAsync(
        string customerId, int amountCents, string reference, string idempotencyKey)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, "charges")
        {
            Content = JsonContent.Create(new ChargeRequest(customerId, amountCents, reference))
        };
        req.Headers.TryAddWithoutValidation("Idempotency-Key", idempotencyKey);

        HttpResponseMessage resp;
        try
        {
            resp = await http.SendAsync(req);
        }
        catch (Exception ex)
        {
            return new ChargeResult.TransientError(0, ex.Message);
        }

        if (resp.StatusCode == HttpStatusCode.Created)
        {
            var body = await resp.Content.ReadFromJsonAsync<ChargeResponse>();
            return new ChargeResult.Succeeded(body!.ChargeId);
        }

        if (resp.StatusCode == HttpStatusCode.PaymentRequired)
            return new ChargeResult.Declined();

        var errorBody = await resp.Content.ReadAsStringAsync();
        return new ChargeResult.TransientError((int)resp.StatusCode, errorBody);
    }

    public async Task<List<ChargeInfo>> GetChargesByReferenceAsync(string reference)
    {
        var resp = await http.GetAsync($"charges?reference={Uri.EscapeDataString(reference)}");
        resp.EnsureSuccessStatusCode();
        var body = await resp.Content.ReadFromJsonAsync<ChargesResponse>();
        return body?.Charges ?? [];
    }
}

record ChargeRequest(
    [property: JsonPropertyName("customerId")]  string CustomerId,
    [property: JsonPropertyName("amountCents")] int    AmountCents,
    [property: JsonPropertyName("reference")]   string Reference);

record ChargeResponse(
    [property: JsonPropertyName("chargeId")] string ChargeId,
    [property: JsonPropertyName("status")]   string Status);

record ChargesResponse(
    [property: JsonPropertyName("charges")] List<ChargeInfo> Charges);

record ChargeInfo(
    [property: JsonPropertyName("chargeId")]    string ChargeId,
    [property: JsonPropertyName("customerId")]  string CustomerId,
    [property: JsonPropertyName("amountCents")] int    AmountCents,
    [property: JsonPropertyName("reference")]   string Reference,
    [property: JsonPropertyName("status")]      string Status);

abstract class ChargeResult
{
    public sealed class Succeeded(string chargeId) : ChargeResult
    {
        public string ChargeId => chargeId;
    }

    public sealed class Declined : ChargeResult { }

    public sealed class TransientError(int statusCode, string detail) : ChargeResult
    {
        public int    StatusCode => statusCode;
        public string Detail     => detail;
    }
}
