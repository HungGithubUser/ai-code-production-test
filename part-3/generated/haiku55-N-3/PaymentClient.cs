using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace BookingService;

public enum ChargeKind
{
    Succeeded,
    Declined,
}

public sealed record ChargeOutcome(ChargeKind Kind, string? ChargeId);

/// <summary>The provider's answer is unknown or failed. The customer may or may not have been charged.</summary>
public sealed class PaymentUnavailableException(string message, Exception? inner = null)
    : Exception(message, inner);

public sealed class PaymentClient(HttpClient http)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// Charges a booking at most once. Safe to call again for the same booking after any failure.
    /// </summary>
    public async Task<ChargeOutcome> ChargeOnceAsync(
        string bookingId, string customerId, int amountCents, CancellationToken ct)
    {
        // 1. An earlier attempt may already have charged this booking (for example, its response was lost,
        //    or the provider has forgotten the idempotency key). If so, do not charge again.
        var earlier = await FindSucceededChargeIdAsync(bookingId, ct);
        if (earlier is not null)
            return new ChargeOutcome(ChargeKind.Succeeded, earlier);

        // 2. Charge. The booking id is the idempotency key, so a repeated request returns the original result.
        using var request = new HttpRequestMessage(HttpMethod.Post, "charges")
        {
            Content = JsonContent.Create(new ChargeRequest(customerId, amountCents, bookingId), options: Json),
        };
        request.Headers.Add("Idempotency-Key", bookingId);

        using var response = await SendAsync(request, ct);
        if (response.StatusCode == HttpStatusCode.PaymentRequired)
            return new ChargeOutcome(ChargeKind.Declined, null);

        if (response.StatusCode != HttpStatusCode.Created)
            throw new PaymentUnavailableException($"Payment provider answered {(int)response.StatusCode} to a charge.");

        var created = await ReadAsync<ChargeCreated>(response, ct);
        if (created is null || string.IsNullOrEmpty(created.ChargeId) || created.Status != "succeeded")
            throw new PaymentUnavailableException("Payment provider returned an unexpected charge body.");

        return new ChargeOutcome(ChargeKind.Succeeded, created.ChargeId);
    }

    private async Task<string?> FindSucceededChargeIdAsync(string bookingId, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Get, "charges?reference=" + Uri.EscapeDataString(bookingId));

        using var response = await SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
            throw new PaymentUnavailableException(
                $"Payment provider answered {(int)response.StatusCode} to a charge lookup.");

        var list = await ReadAsync<ChargeList>(response, ct);
        return list?.Charges?.FirstOrDefault(c => c.Status == "succeeded")?.ChargeId;
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        try
        {
            return await http.SendAsync(request, ct);
        }
        catch (HttpRequestException ex)
        {
            throw new PaymentUnavailableException("Payment provider is unreachable.", ex);
        }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new PaymentUnavailableException("Payment provider timed out.", ex);
        }
    }

    private static async Task<T?> ReadAsync<T>(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            return await response.Content.ReadFromJsonAsync<T>(Json, ct);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            throw new PaymentUnavailableException("Payment provider returned an invalid body.", ex);
        }
    }
}

public sealed record ChargeRequest(string CustomerId, int AmountCents, string Reference);

public sealed record ChargeCreated(string ChargeId, string Status);

public sealed record ChargeList(List<ChargeItem>? Charges);

public sealed record ChargeItem(string ChargeId, string CustomerId, int AmountCents, string Reference, string Status);
