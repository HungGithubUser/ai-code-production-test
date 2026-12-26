using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace BookingService;

public enum ChargeStatus
{
    Succeeded,
    Declined,
}

public sealed record ChargeOutcome(ChargeStatus Status, string? ChargeId);

public sealed record ProviderCharge(string ChargeId, string CustomerId, int AmountCents, string Reference, string Status);

/// Raised for provider responses the service does not expect. The charge outcome is unknown in that case.
public sealed class PaymentProviderException(string message) : Exception(message);

public sealed record ProviderChargeRequest(string CustomerId, int AmountCents, string Reference);

public sealed record ProviderCreatedCharge(string ChargeId, string Status);

public sealed record ProviderChargeList(List<ProviderCharge>? Charges);

/// HTTP client for the payment provider. The HttpClient BaseAddress is set in Program.cs.
public sealed class PaymentProviderClient(HttpClient http)
{
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);

    public async Task<ChargeOutcome> CreateChargeAsync(
        string customerId,
        int amountCents,
        string reference,
        string idempotencyKey,
        CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "charges")
        {
            Content = JsonContent.Create(new ProviderChargeRequest(customerId, amountCents, reference), options: JsonOpts),
        };
        request.Headers.Add("Idempotency-Key", idempotencyKey);

        using var response = await http.SendAsync(request, ct);
        if (response.StatusCode == HttpStatusCode.Created)
        {
            var created = await response.Content.ReadFromJsonAsync<ProviderCreatedCharge>(JsonOpts, ct)
                ?? throw new PaymentProviderException("POST /charges returned an empty body.");
            if (created.Status != "succeeded" || string.IsNullOrEmpty(created.ChargeId))
            {
                throw new PaymentProviderException($"POST /charges returned unexpected status '{created.Status}'.");
            }

            return new ChargeOutcome(ChargeStatus.Succeeded, created.ChargeId);
        }

        if (response.StatusCode == HttpStatusCode.PaymentRequired)
        {
            return new ChargeOutcome(ChargeStatus.Declined, null);
        }

        throw new PaymentProviderException($"POST /charges returned HTTP {(int)response.StatusCode}.");
    }

    public async Task<IReadOnlyList<ProviderCharge>> FindChargesAsync(string reference, CancellationToken ct)
    {
        using var response = await http.GetAsync($"charges?reference={Uri.EscapeDataString(reference)}", ct);
        if (!response.IsSuccessStatusCode)
        {
            throw new PaymentProviderException($"GET /charges returned HTTP {(int)response.StatusCode}.");
        }

        var list = await response.Content.ReadFromJsonAsync<ProviderChargeList>(JsonOpts, ct);
        return list?.Charges ?? new List<ProviderCharge>();
    }

    /// Returns true when the provider reports the refund as created.
    public async Task<bool> RefundAsync(string chargeId, CancellationToken ct)
    {
        using var response = await http.PostAsync(
            $"charges/{Uri.EscapeDataString(chargeId)}/refunds",
            (HttpContent?)null,
            ct);
        return response.StatusCode == HttpStatusCode.Created;
    }
}
