using System.Net;

namespace BookingService;

public enum ChargeOutcome
{
    Succeeded,
    Declined,
    ServerError,
    Unresolved,
}

public record ChargeResult(ChargeOutcome Outcome, string? ChargeId = null);

public record Charge(string ChargeId, string CustomerId, long AmountCents, string Reference, string Status);

public class PaymentClient(IHttpClientFactory factory, ILogger<PaymentClient> logger)
{
    public const string Name = "payments";

    private record ChargeList(List<Charge> Charges);

    private record ChargeCreated(string ChargeId, string Status);

    public async Task<List<Charge>> FindSucceededChargesAsync(string reference)
    {
        using var client = factory.CreateClient(Name);
        var list = await client.GetFromJsonAsync<ChargeList>($"charges?reference={Uri.EscapeDataString(reference)}")
            ?? throw new HttpRequestException("Empty answer from the payment provider.");
        return list.Charges.Where(c => c.Reference == reference && c.Status == "succeeded").ToList();
    }

    public async Task<ChargeResult> ChargeAsync(string idempotencyKey, string customerId, long amountCents, string reference)
    {
        using var client = factory.CreateClient(Name);
        using var request = new HttpRequestMessage(HttpMethod.Post, "charges")
        {
            Content = JsonContent.Create(new { customerId, amountCents, reference }),
        };
        request.Headers.Add("Idempotency-Key", idempotencyKey);
        using var response = await client.SendAsync(request);

        if (response.StatusCode == HttpStatusCode.Created)
        {
            var charge = await response.Content.ReadFromJsonAsync<ChargeCreated>();
            if (charge is { Status: "succeeded" })
            {
                return new ChargeResult(ChargeOutcome.Succeeded, charge.ChargeId);
            }
        }

        if (response.StatusCode == HttpStatusCode.PaymentRequired)
        {
            return new ChargeResult(ChargeOutcome.Declined);
        }

        logger.LogWarning("Charge {Key} got status {Status}", idempotencyKey, (int)response.StatusCode);
        return new ChargeResult((int)response.StatusCode >= 500 ? ChargeOutcome.ServerError : ChargeOutcome.Unresolved);
    }

    public async Task RefundAsync(string chargeId)
    {
        using var client = factory.CreateClient(Name);
        using var response = await client.PostAsync($"charges/{Uri.EscapeDataString(chargeId)}/refunds", null);
        response.EnsureSuccessStatusCode();
    }
}
