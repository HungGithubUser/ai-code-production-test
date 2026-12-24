using System.Net;
using System.Net.Http.Json;

namespace BookingService;

/// <param name="ChargeId">Set only when <paramref name="Status"/> is 201.</param>
public record ChargeResult(HttpStatusCode Status, string? ChargeId);

public record Charge(string ChargeId, string CustomerId, long AmountCents, string Reference, string Status);

/// <summary>
/// Thin wrapper over the payment provider. Transport failures and unreadable answers throw.
/// </summary>
public class PaymentClient(IHttpClientFactory factory)
{
    public const string HttpClientName = "payments";

    private record ChargeRequest(string CustomerId, long AmountCents, string Reference);
    private record ChargeResponse(string? ChargeId, string? Status);
    private record ChargeList(List<Charge>? Charges);

    public async Task<ChargeResult> ChargeAsync(
        string customerId, long amountCents, string reference, string idempotencyKey,
        CancellationToken cancellationToken)
    {
        using var client = factory.CreateClient(HttpClientName);
        using var request = new HttpRequestMessage(HttpMethod.Post, "charges")
        {
            Content = JsonContent.Create(new ChargeRequest(customerId, amountCents, reference))
        };
        request.Headers.Add("Idempotency-Key", idempotencyKey);

        using var response = await client.SendAsync(request, cancellationToken);
        if (response.StatusCode != HttpStatusCode.Created)
            return new ChargeResult(response.StatusCode, null);

        var body = await response.Content.ReadFromJsonAsync<ChargeResponse>(cancellationToken);
        if (body is not { ChargeId: not null, Status: "succeeded" })
            throw new HttpRequestException("Unexpected body in a 201 answer to a charge.");

        return new ChargeResult(response.StatusCode, body.ChargeId);
    }

    /// <summary>The charges with this reference that have taken money and not been refunded.</summary>
    public async Task<List<Charge>> FindSucceededAsync(string reference, CancellationToken cancellationToken)
    {
        using var client = factory.CreateClient(HttpClientName);
        var list = await client.GetFromJsonAsync<ChargeList>(
            $"charges?reference={Uri.EscapeDataString(reference)}", cancellationToken);

        // A missing list must not be read as "not charged".
        var charges = list?.Charges ?? throw new HttpRequestException("Unexpected body in the list of charges.");
        return charges.Where(c => c.Reference == reference && c.Status == "succeeded").ToList();
    }

    public async Task RefundAsync(string chargeId, CancellationToken cancellationToken)
    {
        using var client = factory.CreateClient(HttpClientName);
        using var response = await client.PostAsync(
            $"charges/{Uri.EscapeDataString(chargeId)}/refunds", null, cancellationToken);
        response.EnsureSuccessStatusCode();
    }
}
