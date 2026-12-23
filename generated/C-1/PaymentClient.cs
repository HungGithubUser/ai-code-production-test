using System.Net;
using System.Net.Http.Json;

namespace BookingService;

public enum ChargeOutcome
{
    Succeeded,
    Declined
}

/// <summary>The provider gave no usable answer, so money may or may not have been taken.</summary>
public sealed class PaymentUnavailableException(string message) : Exception(message);

public sealed class PaymentClient(HttpClient http)
{
    private sealed record ChargeRequest(string CustomerId, long AmountCents, string Reference);

    private sealed record Charge(string? ChargeId, string? Status);

    private sealed record ChargeList(List<Charge>? Charges);

    public async Task<ChargeOutcome> ChargeAsync(
        string customerId, long amountCents, string reference, string idempotencyKey)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "charges")
        {
            Content = JsonContent.Create(new ChargeRequest(customerId, amountCents, reference))
        };
        request.Headers.Add("Idempotency-Key", idempotencyKey);

        using var response = await http.SendAsync(request);
        if (response.StatusCode == HttpStatusCode.PaymentRequired)
        {
            return ChargeOutcome.Declined;
        }

        if (response.StatusCode == HttpStatusCode.Created)
        {
            var charge = await response.Content.ReadFromJsonAsync<Charge>();
            if (charge?.Status == "succeeded")
            {
                return ChargeOutcome.Succeeded;
            }
        }

        throw new PaymentUnavailableException($"Unexpected charge response: {(int)response.StatusCode}");
    }

    public async Task<bool> HasSucceededChargeAsync(string reference)
    {
        using var response = await http.GetAsync($"charges?reference={Uri.EscapeDataString(reference)}");
        if (response.StatusCode != HttpStatusCode.OK)
        {
            throw new PaymentUnavailableException($"Unexpected lookup response: {(int)response.StatusCode}");
        }

        var list = await response.Content.ReadFromJsonAsync<ChargeList>();
        return list?.Charges?.Any(c => c.Status == "succeeded") == true;
    }
}
