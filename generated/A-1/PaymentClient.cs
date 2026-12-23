using System.Net;

namespace BookingService;

/// <summary>A null charge id means the provider declined and took no money.</summary>
public record ChargeResult(string? ChargeId);

public class PaymentClient(IHttpClientFactory clients)
{
    public const string HttpClientName = "payments";

    private record ChargeRequest(string CustomerId, long AmountCents, string Reference);
    private record Charge(string? ChargeId, string? Status, string? Reference);
    private record ChargeList(List<Charge>? Charges);

    /// <summary>Throws when the outcome is unknown.</summary>
    public async Task<ChargeResult> ChargeAsync(string customerId, long amountCents, string reference)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "charges")
        {
            Content = JsonContent.Create(new ChargeRequest(customerId, amountCents, reference))
        };
        request.Headers.Add("Idempotency-Key", reference);

        using var response = await clients.CreateClient(HttpClientName).SendAsync(request);
        if (response.StatusCode == HttpStatusCode.PaymentRequired) return new ChargeResult(null);
        response.EnsureSuccessStatusCode();

        var charge = await response.Content.ReadFromJsonAsync<Charge>();
        return charge is { Status: "succeeded", ChargeId: not null }
            ? new ChargeResult(charge.ChargeId)
            : throw new HttpRequestException($"Unexpected charge response with status '{charge?.Status}'.");
    }

    public async Task<string?> FindSucceededChargeAsync(string reference)
    {
        var list = await clients.CreateClient(HttpClientName)
            .GetFromJsonAsync<ChargeList>($"charges?reference={Uri.EscapeDataString(reference)}");
        return list?.Charges?.FirstOrDefault(c => c.Reference == reference && c.Status == "succeeded")?.ChargeId;
    }
}
