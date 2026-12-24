using System.Net;

namespace BookingService;

public enum ChargeOutcome
{
    Succeeded,
    Declined,
    InternalError, // a 500, which the provider may have saved under the idempotency key
    Unknown,
}

public record ChargeResult(ChargeOutcome Outcome, string? ChargeId = null);

public record Charge(string ChargeId, string CustomerId, long AmountCents, string Reference, string Status);

public class PaymentClient(HttpClient http)
{
    public async Task<ChargeResult> ChargeAsync(
        string customerId, long amountCents, string reference, string idempotencyKey, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "charges")
        {
            Content = JsonContent.Create(new { customerId, amountCents, reference }),
        };
        request.Headers.Add("Idempotency-Key", idempotencyKey);

        using var response = await http.SendAsync(request, ct);
        switch (response.StatusCode)
        {
            case HttpStatusCode.Created:
                var charge = await response.Content.ReadFromJsonAsync<ChargeResponse>(ct);
                return charge is { Status: "succeeded", ChargeId: { } id }
                    ? new ChargeResult(ChargeOutcome.Succeeded, id)
                    : new ChargeResult(ChargeOutcome.Unknown);
            case HttpStatusCode.PaymentRequired:
                return new ChargeResult(ChargeOutcome.Declined);
            case HttpStatusCode.InternalServerError:
                return new ChargeResult(ChargeOutcome.InternalError);
            default:
                return new ChargeResult(ChargeOutcome.Unknown);
        }
    }

    public async Task<IReadOnlyList<Charge>> ListChargesAsync(string reference, CancellationToken ct)
    {
        var list = await http.GetFromJsonAsync<ChargeList>(
            $"charges?reference={Uri.EscapeDataString(reference)}", ct);
        return list?.Charges ?? throw new HttpRequestException("The payment provider returned no charge list.");
    }

    public async Task RefundAsync(string chargeId, CancellationToken ct)
    {
        using var response = await http.PostAsync($"charges/{Uri.EscapeDataString(chargeId)}/refunds", null, ct);
        response.EnsureSuccessStatusCode();
    }

    private record ChargeResponse(string? ChargeId, string? Status);

    private record ChargeList(List<Charge>? Charges);
}
