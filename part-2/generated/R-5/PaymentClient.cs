using System.Net;
using System.Text.Json;

namespace BookingService;

public enum ChargeOutcome
{
    Succeeded,
    Declined,
    /// <summary>A 500, which the provider may have saved against the idempotency key.</summary>
    ServerError,
    /// <summary>Anything else, including "key in use": try the same key again later.</summary>
    Unknown
}

public sealed record ChargeResult(ChargeOutcome Outcome, string? ChargeId = null);

public sealed class PaymentClient(HttpClient http)
{
    private sealed record ChargeRequest(string CustomerId, long AmountCents, string Reference);
    private sealed record Charge(string? ChargeId, string? Reference, string? Status);
    private sealed record ChargeList(List<Charge>? Charges);

    public async Task<ChargeResult> ChargeAsync(
        string idempotencyKey, string customerId, long amountCents, string reference)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "charges")
        {
            Content = JsonContent.Create(new ChargeRequest(customerId, amountCents, reference))
        };
        request.Headers.Add("Idempotency-Key", idempotencyKey);

        try
        {
            using var response = await http.SendAsync(request);
            switch (response.StatusCode)
            {
                case HttpStatusCode.Created:
                    var charge = await response.Content.ReadFromJsonAsync<Charge>();
                    return charge is { ChargeId: not null, Status: "succeeded" }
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
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or JsonException)
        {
            // No usable answer: the charge may or may not have happened.
            return new ChargeResult(ChargeOutcome.Unknown);
        }
    }

    /// <summary>Returns the id of a successful charge with this reference, if there is one.</summary>
    public async Task<string?> FindSucceededChargeAsync(string reference)
    {
        var list = await http.GetFromJsonAsync<ChargeList>(
            $"charges?reference={Uri.EscapeDataString(reference)}");
        return list?.Charges?
            .FirstOrDefault(c => c.Reference == reference && c.Status == "succeeded")?
            .ChargeId;
    }
}
