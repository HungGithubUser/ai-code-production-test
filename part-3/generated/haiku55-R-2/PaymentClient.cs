using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace BookingService;

/// <summary>
/// The outcome is unknown (timeout, 5xx, 409 in progress, ...). The charge may or may not have been taken.
/// </summary>
public sealed class PaymentUnavailableException(string message, Exception? inner = null)
    : Exception(message, inner);

public enum ChargeResultKind
{
    Succeeded,
    Declined,
}

public sealed record ChargeResult(ChargeResultKind Kind, string? ChargeId);

public sealed class PaymentClient(HttpClient http)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private sealed record ChargeRequest(string CustomerId, long AmountCents, string Reference);
    private sealed record ChargeResponse(string? ChargeId, string? Status);
    private sealed record ChargeListResponse(List<ChargeItem>? Charges);
    private sealed record ChargeItem(string? ChargeId, string? CustomerId, long AmountCents, string? Reference, string? Status);
    private sealed record ProviderError(string? Error);

    /// <summary>Returns the id of a succeeded charge with this reference, or null if there is none.</summary>
    public async Task<string?> FindSucceededChargeIdAsync(string reference, CancellationToken ct)
    {
        try
        {
            using var response = await http.GetAsync($"charges?reference={Uri.EscapeDataString(reference)}", ct);
            if (!response.IsSuccessStatusCode)
                throw new PaymentUnavailableException($"Charge lookup returned HTTP {(int)response.StatusCode}.");

            var body = await response.Content.ReadFromJsonAsync<ChargeListResponse>(JsonOptions, ct);
            var charge = body?.Charges?.FirstOrDefault(c => c.Status == "succeeded" && !string.IsNullOrEmpty(c.ChargeId));
            return charge?.ChargeId;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            throw new PaymentUnavailableException("Charge lookup failed.", ex);
        }
    }

    /// <summary>
    /// Charges the customer. Returns Succeeded or Declined; any other outcome throws PaymentUnavailableException.
    /// </summary>
    public async Task<ChargeResult> ChargeAsync(string idempotencyKey, string customerId, long amountCents, string reference, CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "charges")
            {
                Content = JsonContent.Create(new ChargeRequest(customerId, amountCents, reference), options: JsonOptions),
            };
            request.Headers.Add("Idempotency-Key", idempotencyKey);

            using var response = await http.SendAsync(request, ct);

            if (response.StatusCode == HttpStatusCode.Created)
            {
                var body = await response.Content.ReadFromJsonAsync<ChargeResponse>(JsonOptions, ct);
                if (body?.Status == "succeeded" && !string.IsNullOrEmpty(body.ChargeId))
                    return new ChargeResult(ChargeResultKind.Succeeded, body.ChargeId);

                throw new PaymentUnavailableException("Charge response did not report success.");
            }

            if (response.StatusCode == HttpStatusCode.PaymentRequired)
            {
                var error = await response.Content.ReadFromJsonAsync<ProviderError>(JsonOptions, ct);
                if (error?.Error == "card_declined")
                    return new ChargeResult(ChargeResultKind.Declined, null);
            }

            throw new PaymentUnavailableException($"Charge returned HTTP {(int)response.StatusCode}.");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            throw new PaymentUnavailableException("Charge request failed.", ex);
        }
    }
}
