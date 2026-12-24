using System.Net;
using System.Net.Http.Json;

namespace BookingService;

public enum ChargeOutcome
{
    Succeeded,
    Declined,
    ServerError,
    Unknown,
}

public sealed record ChargeResult(ChargeOutcome Outcome, string? ChargeId = null);

public sealed class PaymentClient(HttpClient http)
{
    private sealed record ChargeRequest(string CustomerId, long AmountCents, string Reference);
    private sealed record Charge(string? ChargeId, string? Status, string? Reference);
    private sealed record ChargeList(List<Charge>? Charges);

    public async Task<string?> FindSucceededChargeAsync(string reference, CancellationToken ct)
    {
        var list = await http.GetFromJsonAsync<ChargeList>(
            $"charges?reference={Uri.EscapeDataString(reference)}", ct);

        // A malformed answer must not be read as "there is no charge".
        if (list?.Charges is null)
            throw new HttpRequestException("The payment provider returned no charge list.");

        return list.Charges.FirstOrDefault(c => c.Status == "succeeded" && c.Reference == reference)?.ChargeId;
    }

    public async Task<ChargeResult> ChargeAsync(
        string idempotencyKey, string customerId, long amountCents, string reference, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "charges")
        {
            Content = JsonContent.Create(new ChargeRequest(customerId, amountCents, reference)),
        };
        request.Headers.Add("Idempotency-Key", idempotencyKey);

        using var response = await http.SendAsync(request, ct);

        if (response.StatusCode == HttpStatusCode.PaymentRequired)
            return new ChargeResult(ChargeOutcome.Declined);

        if ((int)response.StatusCode >= 500)
            return new ChargeResult(ChargeOutcome.ServerError);

        if (response.StatusCode == HttpStatusCode.Created)
        {
            var charge = await response.Content.ReadFromJsonAsync<Charge>(ct);
            if (charge is { Status: "succeeded", ChargeId: not null })
                return new ChargeResult(ChargeOutcome.Succeeded, charge.ChargeId);
        }

        // Includes 409 idempotency_key_in_use: the first request is still running.
        return new ChargeResult(ChargeOutcome.Unknown);
    }
}
