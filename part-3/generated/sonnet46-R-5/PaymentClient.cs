namespace BookingService;

using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Serialization;

class PaymentClient(HttpClient http)
{
    public async Task<ChargeOutcome> ChargeAsync(
        string customerId,
        int amountCents,
        string reference,
        string paymentIdempotencyKey,
        CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "charges");
        req.Headers.TryAddWithoutValidation("Idempotency-Key", paymentIdempotencyKey);
        req.Content = JsonContent.Create(new { customerId, amountCents, reference });

        HttpResponseMessage resp;
        try
        {
            resp = await http.SendAsync(req, ct);
        }
        catch
        {
            return new ChargeOutcome(ChargeStatus.TransientError, null);
        }

        using (resp)
        {
            if (resp.StatusCode == HttpStatusCode.Created)
            {
                var body = await resp.Content.ReadFromJsonAsync<ChargeBody>(cancellationToken: ct);
                return new ChargeOutcome(ChargeStatus.Succeeded, body?.ChargeId);
            }
            if (resp.StatusCode == HttpStatusCode.PaymentRequired)
                return new ChargeOutcome(ChargeStatus.Declined, null);
            if (resp.StatusCode == HttpStatusCode.Conflict)
                return new ChargeOutcome(ChargeStatus.KeyInUse, null);
            return new ChargeOutcome(ChargeStatus.TransientError, null);
        }
    }

    public async Task<List<ChargeInfo>> GetByReferenceAsync(string reference, CancellationToken ct = default)
    {
        try
        {
            var resp = await http.GetFromJsonAsync<ChargeListBody>(
                $"charges?reference={Uri.EscapeDataString(reference)}", ct);
            return resp?.Charges ?? [];
        }
        catch
        {
            return [];
        }
    }
}

enum ChargeStatus { Succeeded, Declined, KeyInUse, TransientError }

record ChargeOutcome(ChargeStatus Status, string? ChargeId);

record ChargeBody([property: JsonPropertyName("chargeId")] string ChargeId);

record ChargeInfo(
    [property: JsonPropertyName("chargeId")]   string ChargeId,
    [property: JsonPropertyName("customerId")] string CustomerId,
    [property: JsonPropertyName("amountCents")] int AmountCents,
    [property: JsonPropertyName("reference")]  string Reference,
    [property: JsonPropertyName("status")]     string Status);

record ChargeListBody([property: JsonPropertyName("charges")] List<ChargeInfo> Charges);
