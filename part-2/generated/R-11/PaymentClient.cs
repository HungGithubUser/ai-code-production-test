using System.Net;
using System.Text.Json;

namespace BookingService;

public enum ChargeOutcome
{
    Succeeded,
    Declined,
    /// <summary>A 500: the provider may have saved it for the key, and money may or may not have moved.</summary>
    ServerError,
    /// <summary>Anything else: the result is not known.</summary>
    Unknown
}

public sealed record ChargeResult(ChargeOutcome Outcome, string? ChargeId = null);

public sealed record Charge(string ChargeId, string CustomerId, int AmountCents, string Reference, string Status);

public sealed class PaymentClient(HttpClient http)
{
    private sealed record ChargeRequest(string CustomerId, int AmountCents, string Reference);
    private sealed record ChargeResponse(string? ChargeId, string? Status);
    private sealed record ChargeList(List<Charge> Charges);

    public async Task<ChargeResult> ChargeAsync(string idempotencyKey, string customerId, int amountCents, string reference)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "charges")
        {
            Content = JsonContent.Create(new ChargeRequest(customerId, amountCents, reference))
        };
        request.Headers.TryAddWithoutValidation("Idempotency-Key", idempotencyKey);

        try
        {
            using var response = await http.SendAsync(request);
            switch (response.StatusCode)
            {
                case HttpStatusCode.Created:
                    var body = await response.Content.ReadFromJsonAsync<ChargeResponse>();
                    return body is { Status: "succeeded", ChargeId: not null }
                        ? new ChargeResult(ChargeOutcome.Succeeded, body.ChargeId)
                        : new ChargeResult(ChargeOutcome.Unknown);
                case HttpStatusCode.PaymentRequired:
                    return new ChargeResult(ChargeOutcome.Declined);
                case HttpStatusCode.InternalServerError:
                    return new ChargeResult(ChargeOutcome.ServerError);
                default:
                    return new ChargeResult(ChargeOutcome.Unknown);
            }
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or JsonException)
        {
            return new ChargeResult(ChargeOutcome.Unknown);
        }
    }

    /// <summary>The charges for a reference that still hold the customer's money. Throws if that cannot be determined.</summary>
    public async Task<List<Charge>> FindSucceededAsync(string reference)
    {
        var list = await http.GetFromJsonAsync<ChargeList>($"charges?reference={Uri.EscapeDataString(reference)}")
                   ?? throw new JsonException("Empty charge list response.");
        return list.Charges
            .Where(c => c.Status == "succeeded" && c.Reference == reference)
            .OrderBy(c => c.ChargeId, StringComparer.Ordinal)
            .ToList();
    }

    public async Task RefundAsync(string chargeId)
    {
        using var response = await http.PostAsync($"charges/{Uri.EscapeDataString(chargeId)}/refunds", null);
        response.EnsureSuccessStatusCode();
    }
}
