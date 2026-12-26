using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace BookingService.Payments;

public enum ChargeResultKind
{
    Succeeded,
    Declined,
}

public sealed record ChargeOutcome(ChargeResultKind Kind, string? ChargeId);

/// <summary>
/// The provider's answer is unknown or unusable. The charge may or may not have happened,
/// so the booking must stay pending and be resolved later.
/// </summary>
public sealed class PaymentUnavailableException(string message) : Exception(message);

public sealed class PaymentClient(HttpClient http, ILogger<PaymentClient> log)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// Looks up a succeeded charge for a reference. Used before every charge attempt, so a charge
    /// that already happened is never repeated, even after the provider has forgotten an idempotency key.
    /// </summary>
    public async Task<string?> FindSucceededChargeIdAsync(string reference, CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "charges?reference=" + Uri.EscapeDataString(reference));
            using var response = await SendAsync(request, ct);
            if (response.StatusCode != HttpStatusCode.OK)
                throw new PaymentUnavailableException($"GET /charges answered {(int)response.StatusCode}.");

            var list = await ReadJsonAsync<ChargeListResponse>(response, ct);
            return list.Charges?.FirstOrDefault(c => c.Status == "succeeded")?.ChargeId;
        }
        catch (JsonException ex)
        {
            throw new PaymentUnavailableException(ex.Message);
        }
    }

    /// <summary>
    /// Charges once for a booking. The provider idempotency key is the booking id, so repeated
    /// attempts for the same booking are answered from the provider's saved result.
    /// </summary>
    public async Task<ChargeOutcome> ChargeOnceAsync(string idempotencyKey, string customerId, int amountCents, string reference, CancellationToken ct)
    {
        var existing = await FindSucceededChargeIdAsync(reference, ct);
        if (existing is not null)
            return new ChargeOutcome(ChargeResultKind.Succeeded, existing);

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "charges")
            {
                Content = JsonContent.Create(new ChargeRequest(customerId, amountCents, reference), options: JsonOptions),
            };
            request.Headers.Add("Idempotency-Key", idempotencyKey);

            using var response = await SendAsync(request, ct);
            switch (response.StatusCode)
            {
                case HttpStatusCode.Created:
                    var created = await ReadJsonAsync<ChargeCreatedResponse>(response, ct);
                    if (created.Status != "succeeded" || string.IsNullOrEmpty(created.ChargeId))
                        throw new PaymentUnavailableException($"Unexpected charge status '{created.Status}'.");
                    return new ChargeOutcome(ChargeResultKind.Succeeded, created.ChargeId);

                case HttpStatusCode.PaymentRequired:
                    return new ChargeOutcome(ChargeResultKind.Declined, null);

                default:
                    log.LogWarning("Payment provider answered {Status} for reference {Reference}", (int)response.StatusCode, reference);
                    throw new PaymentUnavailableException($"POST /charges answered {(int)response.StatusCode}.");
            }
        }
        catch (JsonException ex)
        {
            throw new PaymentUnavailableException(ex.Message);
        }
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        try
        {
            return await http.SendAsync(request, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            // Includes timeouts. The outcome at the provider is unknown.
            throw new PaymentUnavailableException(ex.Message);
        }
    }

    private static async Task<T> ReadJsonAsync<T>(HttpResponseMessage response, CancellationToken ct) where T : class
    {
        return await response.Content.ReadFromJsonAsync<T>(JsonOptions, ct)
            ?? throw new PaymentUnavailableException("Empty response body from payment provider.");
    }
}

public sealed record ChargeRequest(string CustomerId, int AmountCents, string Reference);

public sealed record ChargeCreatedResponse(string ChargeId, string Status);

public sealed record ChargeListItem(string ChargeId, string CustomerId, int AmountCents, string Reference, string Status);

public sealed record ChargeListResponse(List<ChargeListItem>? Charges);
