using System.Net;
using System.Net.Http.Json;

namespace BookingService;

public enum ChargeOutcome
{
    Succeeded,
    Declined,
    ServerError, // HTTP 500: the provider may have saved this answer for the key
    Unknown
}

public record ChargeResult(ChargeOutcome Outcome, string? ChargeId = null);

public class PaymentClient(HttpClient http)
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    public async Task<string?> FindSucceededChargeAsync(string reference)
    {
        var list = await http.GetFromJsonAsync<ChargeList>($"charges?reference={Uri.EscapeDataString(reference)}");
        return list!.Charges.FirstOrDefault(c => c.Status == "succeeded")?.ChargeId;
    }

    public async Task<ChargeResult> ChargeAsync(string customerId, long amountCents, string reference, string idempotencyKey)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "charges")
        {
            Content = JsonContent.Create(new { customerId, amountCents, reference })
        };
        request.Headers.Add("Idempotency-Key", idempotencyKey);

        using var response = await http.SendAsync(request);
        switch (response.StatusCode)
        {
            case HttpStatusCode.Created:
                var charge = await response.Content.ReadFromJsonAsync<Charge>();
                return charge is { Status: "succeeded" }
                    ? new ChargeResult(ChargeOutcome.Succeeded, charge.ChargeId)
                    : new ChargeResult(ChargeOutcome.Unknown);
            case HttpStatusCode.PaymentRequired:
                return new ChargeResult(ChargeOutcome.Declined);
            case HttpStatusCode.InternalServerError:
                return new ChargeResult(ChargeOutcome.ServerError);
            default: // includes 409 idempotency_key_in_use
                return new ChargeResult(ChargeOutcome.Unknown);
        }
    }

    private record Charge(string ChargeId, string Status);

    private record ChargeList(List<Charge> Charges);
}
