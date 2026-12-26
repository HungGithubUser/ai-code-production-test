using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace BookingService;

/// <summary>The provider could not give a definite answer (network error, timeout, 5xx, unexpected reply).</summary>
public sealed class PaymentUnavailableException(string message, Exception? inner = null) : Exception(message, inner)
{
}

public enum ChargeOutcome
{
    Succeeded,
    Declined,
}

public sealed record ChargeResult(ChargeOutcome Outcome, string? ChargeId);

public sealed record ProviderCharge(string ChargeId, string CustomerId, long AmountCents, string Reference, string Status);

internal sealed record ChargeRequest(string CustomerId, long AmountCents, string Reference);

internal sealed record ChargeCreated(string ChargeId, string Status);

internal sealed record ChargeList(List<ProviderCharge>? Charges);

public sealed class PaymentProvider(HttpClient http)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// Charges the customer. The provider de-duplicates on <paramref name="idempotencyKey"/>, so
    /// repeating a charge with the same key returns the original result and takes no money again.
    /// </summary>
    public async Task<ChargeResult> ChargeAsync(
        string customerId, long amountCents, string reference, string idempotencyKey, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "charges")
        {
            Content = JsonContent.Create(new ChargeRequest(customerId, amountCents, reference), options: Json),
        };
        request.Headers.Add("Idempotency-Key", idempotencyKey);

        using var response = await SendAsync(request, ct);

        if (response.StatusCode == HttpStatusCode.PaymentRequired)
            return new ChargeResult(ChargeOutcome.Declined, null);

        if (response.StatusCode is not (HttpStatusCode.Created or HttpStatusCode.OK))
            throw new PaymentUnavailableException($"charge returned HTTP {(int)response.StatusCode}");

        var created = await response.Content.ReadFromJsonAsync<ChargeCreated>(Json, ct);
        if (created is null || created.Status != "succeeded" || string.IsNullOrEmpty(created.ChargeId))
            throw new PaymentUnavailableException("charge reply did not report a succeeded charge");

        return new ChargeResult(ChargeOutcome.Succeeded, created.ChargeId);
    }

    public async Task<IReadOnlyList<ProviderCharge>> ListChargesAsync(string reference, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Get, $"charges?reference={Uri.EscapeDataString(reference)}");

        using var response = await SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
            throw new PaymentUnavailableException($"list charges returned HTTP {(int)response.StatusCode}");

        var body = await response.Content.ReadFromJsonAsync<ChargeList>(Json, ct);
        return body?.Charges ?? new List<ProviderCharge>();
    }

    public async Task RefundAsync(string chargeId, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Post, $"charges/{Uri.EscapeDataString(chargeId)}/refunds");

        using var response = await SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
            throw new PaymentUnavailableException($"refund returned HTTP {(int)response.StatusCode}");
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        try
        {
            return await http.SendAsync(request, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException
                                   || (ex is TaskCanceledException && !ct.IsCancellationRequested))
        {
            // TaskCanceledException here is the HttpClient timeout, not a caller cancellation.
            throw new PaymentUnavailableException("payment provider unreachable or timed out", ex);
        }
    }
}
