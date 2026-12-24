using System.Net;
using System.Net.Http.Json;

namespace BookingService;

public enum ChargeOutcome
{
    Succeeded,
    Declined,
    InProgress, // the provider is still handling an earlier request with this key
    Error,      // a 5xx that the provider may have saved under the key
    Unknown     // anything else: we cannot tell what happened
}

public sealed record ChargeResult(ChargeOutcome Outcome, string? ChargeId = null);

public sealed record Charge(string ChargeId, string CustomerId, long AmountCents, string Reference, string Status);

public sealed class PaymentClient(HttpClient http)
{
    private sealed record ChargeResponse(string? ChargeId, string? Status);

    private sealed record ChargeList(List<Charge>? Charges);

    public async Task<ChargeResult> ChargeAsync(
        string key, string customerId, long amountCents, string reference, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "charges")
        {
            Content = JsonContent.Create(new { customerId, amountCents, reference })
        };
        request.Headers.Add("Idempotency-Key", key);
        using var response = await http.SendAsync(request, ct);

        switch (response.StatusCode)
        {
            case HttpStatusCode.Created:
                var body = await response.Content.ReadFromJsonAsync<ChargeResponse>(ct);
                return body is { Status: "succeeded", ChargeId: { } chargeId }
                    ? new ChargeResult(ChargeOutcome.Succeeded, chargeId)
                    : new ChargeResult(ChargeOutcome.Unknown);
            case HttpStatusCode.PaymentRequired:
                return new ChargeResult(ChargeOutcome.Declined);
            case HttpStatusCode.Conflict:
                return new ChargeResult(ChargeOutcome.InProgress);
            // Gateway errors: the request may well still be running behind the gateway.
            case HttpStatusCode.BadGateway:
            case HttpStatusCode.GatewayTimeout:
                return new ChargeResult(ChargeOutcome.Unknown);
            default:
                return new ChargeResult((int)response.StatusCode >= 500 ? ChargeOutcome.Error : ChargeOutcome.Unknown);
        }
    }

    public async Task<List<Charge>> FindChargesAsync(string reference, CancellationToken ct)
    {
        var list = await http.GetFromJsonAsync<ChargeList>(
            $"charges?reference={Uri.EscapeDataString(reference)}", ct);
        return list?.Charges ?? throw new HttpRequestException("Invalid charge list from payment provider.");
    }

    public async Task RefundAsync(string chargeId, CancellationToken ct)
    {
        using var response = await http.PostAsync(
            $"charges/{Uri.EscapeDataString(chargeId)}/refunds", content: null, ct);
        response.EnsureSuccessStatusCode();
    }
}
