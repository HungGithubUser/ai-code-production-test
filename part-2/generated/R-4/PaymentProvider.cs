using System.Net;
using System.Net.Http.Json;

namespace BookingService;

public enum ChargeOutcome
{
    Succeeded,
    Declined,
    ServerError, // HTTP 500: may be a saved answer that the same key will repeat forever
    Unknown,     // anything else: try again later with the same key
}

public readonly record struct ChargeResult(ChargeOutcome Outcome, string? ChargeId = null);

public sealed class PaymentProvider(HttpClient http)
{
    public async Task<ChargeResult> ChargeAsync(
        string customerId, long amountCents, string reference, string idempotencyKey)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "charges")
        {
            Content = JsonContent.Create(new { customerId, amountCents, reference }),
        };
        request.Headers.Add("Idempotency-Key", idempotencyKey);

        using var response = await http.SendAsync(request);
        switch (response.StatusCode)
        {
            case HttpStatusCode.Created:
                var charge = await response.Content.ReadFromJsonAsync<Charge>();
                return charge is { Status: "succeeded", ChargeId: not null }
                    ? new ChargeResult(ChargeOutcome.Succeeded, charge.ChargeId)
                    : new ChargeResult(ChargeOutcome.Unknown);
            case HttpStatusCode.PaymentRequired:
                return new ChargeResult(ChargeOutcome.Declined);
            case HttpStatusCode.InternalServerError:
                return new ChargeResult(ChargeOutcome.ServerError);
            default:
                return new ChargeResult(ChargeOutcome.Unknown);
        }
    }

    /// <summary>Ids of the charges for this reference that took money and were not refunded.</summary>
    public async Task<List<string>> FindSucceededAsync(string reference)
    {
        var list = await http.GetFromJsonAsync<ChargeList>($"charges?reference={Uri.EscapeDataString(reference)}")
                   ?? throw new HttpRequestException("Empty answer from payment provider.");
        return list.Charges
            .Where(c => c.Status == "succeeded" && c.Reference == reference)
            .Select(c => c.ChargeId!)
            .Order(StringComparer.Ordinal)
            .ToList();
    }

    public async Task RefundAsync(string chargeId)
    {
        using var response = await http.PostAsync($"charges/{Uri.EscapeDataString(chargeId)}/refunds", null);
        response.EnsureSuccessStatusCode();
    }

    private sealed record Charge(string? ChargeId, string? Status, string? Reference);
    private sealed record ChargeList(List<Charge> Charges);
}
