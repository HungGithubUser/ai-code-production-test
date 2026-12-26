using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace BookingService.Payments;

public enum ChargeStatus
{
    /// <summary>201 succeeded: the customer was charged.</summary>
    Succeeded,

    /// <summary>402 card_declined: no money was taken.</summary>
    Declined,

    /// <summary>409 idempotency_key_in_use: another request with this key is still running.</summary>
    KeyInUse,

    /// <summary>500: the provider saved this answer under the key, so the key is finished.</summary>
    ServerError,
}

public sealed record ChargeResult(ChargeStatus Status, string? ChargeId);

public sealed record ProviderCharge(string ChargeId, string Status);

/// <summary>
/// Thin client for the payment provider. Transport failures, timeouts and responses it does not
/// recognise are thrown; the booking engine treats those as "outcome unknown" and retries later
/// with the same key.
/// </summary>
public sealed class PaymentProviderClient(HttpClient http)
{
    public async Task<ChargeResult> CreateChargeAsync(
        string customerId,
        long amountCents,
        string reference,
        string idempotencyKey,
        CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "charges")
        {
            Content = JsonContent.Create(new { customerId, amountCents, reference }),
        };
        request.Headers.Add("Idempotency-Key", idempotencyKey);

        using var response = await http.SendAsync(request, ct);
        var body = await response.Content.ReadAsStringAsync(ct);

        if (response.StatusCode == HttpStatusCode.Created)
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.TryGetProperty("status", out var status)
                && status.GetString() == "succeeded"
                && root.TryGetProperty("chargeId", out var idElement)
                && idElement.GetString() is { Length: > 0 } chargeId)
            {
                return new ChargeResult(ChargeStatus.Succeeded, chargeId);
            }

            throw new InvalidOperationException($"Unexpected charge response: {body}");
        }

        if (response.StatusCode == HttpStatusCode.PaymentRequired)
            return new ChargeResult(ChargeStatus.Declined, null);

        if (response.StatusCode == HttpStatusCode.Conflict
            && ReadErrorCode(body) == "idempotency_key_in_use")
        {
            return new ChargeResult(ChargeStatus.KeyInUse, null);
        }

        if (response.StatusCode == HttpStatusCode.InternalServerError)
            return new ChargeResult(ChargeStatus.ServerError, null);

        throw new InvalidOperationException(
            $"Unexpected charge response {(int)response.StatusCode}: {body}");
    }

    public async Task<IReadOnlyList<ProviderCharge>> FindChargesByReferenceAsync(string reference, CancellationToken ct)
    {
        using var response = await http.GetAsync($"charges?reference={Uri.EscapeDataString(reference)}", ct);
        var body = await response.Content.ReadAsStringAsync(ct);

        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(
                $"Charge lookup failed with {(int)response.StatusCode}: {body}");
        }

        using var doc = JsonDocument.Parse(body);
        var charges = new List<ProviderCharge>();
        foreach (var item in doc.RootElement.GetProperty("charges").EnumerateArray())
        {
            charges.Add(new ProviderCharge(
                item.GetProperty("chargeId").GetString()!,
                item.GetProperty("status").GetString()!));
        }

        return charges;
    }

    private static string? ReadErrorCode(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String
                ? error.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
