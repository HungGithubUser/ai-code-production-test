using System.Net;

namespace BookingService;

public enum ChargeOutcome
{
    Succeeded,
    Declined,

    // The provider answered 500. It saves and repeats that answer for the same key.
    Failed,

    // No usable answer: the charge may still be in progress.
    Unknown
}

public record ChargeResult(ChargeOutcome Outcome, string? ChargeId = null);

public class PaymentClient(HttpClient http)
{
    public async Task<ChargeResult> ChargeAsync(
        string customerId, long amountCents, string reference, string idempotencyKey, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "charges")
        {
            Content = JsonContent.Create(new { customerId, amountCents, reference })
        };
        request.Headers.Add("Idempotency-Key", idempotencyKey);

        using var response = await http.SendAsync(request, ct);
        switch (response.StatusCode)
        {
            case HttpStatusCode.Created:
                var charge = await response.Content.ReadFromJsonAsync<Charge>(ct);
                return charge?.ChargeId is { } id
                    ? new ChargeResult(ChargeOutcome.Succeeded, id)
                    : new ChargeResult(ChargeOutcome.Unknown);
            case HttpStatusCode.PaymentRequired:
                return new ChargeResult(ChargeOutcome.Declined);
            case HttpStatusCode.InternalServerError:
                return new ChargeResult(ChargeOutcome.Failed);
            default:
                return new ChargeResult(ChargeOutcome.Unknown);
        }
    }

    /// <summary>The id of a successful charge with this reference, or null if there is none.</summary>
    public async Task<string?> FindSucceededChargeAsync(string reference, CancellationToken ct)
    {
        var list = await http.GetFromJsonAsync<ChargeList>(
            $"charges?reference={Uri.EscapeDataString(reference)}", ct);
        if (list?.Charges is null) throw new InvalidOperationException("Invalid charge list from provider.");
        return list.Charges.FirstOrDefault(c => c.Reference == reference && c.Status == "succeeded")?.ChargeId;
    }

    private record Charge(string? ChargeId, string? Reference, string? Status);

    private record ChargeList(List<Charge>? Charges);
}
