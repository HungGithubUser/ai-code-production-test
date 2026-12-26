using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace BookingService.Payments;

/// <summary>The provider answered 402 card_declined: no money was taken.</summary>
public sealed class PaymentDeclinedException : Exception
{
    public PaymentDeclinedException() : base("card_declined")
    {
    }
}

/// <summary>
/// The provider failed or did not answer clearly. A charge may or may not exist;
/// the booking must stay reserved until the provider is asked again.
/// </summary>
public sealed class PaymentUnavailableException : Exception
{
    public PaymentUnavailableException(string message) : base(message)
    {
    }
}

/// <summary>What the provider holds for a reference.</summary>
public sealed record ChargeLookup(string? SucceededChargeId, bool Refunded);

public sealed class PaymentClient(HttpClient http)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// Charges the customer once. The idempotency key makes a retry return the original charge.
    /// Returns the charge id on success; throws <see cref="PaymentDeclinedException"/> on decline.
    /// </summary>
    public async Task<string> CreateChargeAsync(
        string customerId, int amountCents, string reference, string idempotencyKey, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "charges")
        {
            Content = JsonContent.Create(new ChargeRequest(customerId, amountCents, reference), options: JsonOptions),
        };
        request.Headers.Add("Idempotency-Key", idempotencyKey);

        using var response = await SendAsync(request, ct);
        if (response.StatusCode == HttpStatusCode.PaymentRequired)
        {
            throw new PaymentDeclinedException();
        }

        if (response.StatusCode != HttpStatusCode.Created)
        {
            throw Unexpected("POST /charges", response);
        }

        var created = await ReadAsync<ChargeCreated>(response, ct);
        if (created.Status != "succeeded" || string.IsNullOrEmpty(created.ChargeId))
        {
            throw new PaymentUnavailableException("POST /charges returned an unexpected body.");
        }

        return created.ChargeId;
    }

    /// <summary>Lists the charges recorded under a reference.</summary>
    public async Task<ChargeLookup> FindChargesAsync(string reference, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Get, $"charges?reference={Uri.EscapeDataString(reference)}");

        using var response = await SendAsync(request, ct);
        if (response.StatusCode != HttpStatusCode.OK)
        {
            throw Unexpected("GET /charges", response);
        }

        var list = await ReadAsync<ChargeList>(response, ct);
        var charges = list.Charges ?? new List<ChargeItem>();

        var succeeded = charges.FirstOrDefault(c => c.Status == "succeeded")?.ChargeId;
        var refunded = charges.Any(c => c.Status == "refunded");
        return new ChargeLookup(succeeded, refunded);
    }

    public async Task RefundAsync(string chargeId, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Post, $"charges/{Uri.EscapeDataString(chargeId)}/refunds");

        using var response = await SendAsync(request, ct);
        if (response.StatusCode != HttpStatusCode.Created)
        {
            throw Unexpected("POST /charges/{id}/refunds", response);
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
            throw new PaymentUnavailableException($"{request.Method} request failed: {ex.Message}");
        }
    }

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response, CancellationToken ct) where T : class
    {
        try
        {
            return await response.Content.ReadFromJsonAsync<T>(JsonOptions, ct)
                ?? throw new PaymentUnavailableException("Provider returned an empty body.");
        }
        catch (Exception ex) when (ex is JsonException or HttpRequestException or IOException or TaskCanceledException)
        {
            throw new PaymentUnavailableException($"Provider response could not be read: {ex.Message}");
        }
    }

    private static PaymentUnavailableException Unexpected(string operation, HttpResponseMessage response) =>
        new($"{operation} returned HTTP {(int)response.StatusCode}.");
}

internal sealed record ChargeRequest(string CustomerId, int AmountCents, string Reference);

internal sealed record ChargeCreated(string? ChargeId, string? Status);

internal sealed record ChargeList(List<ChargeItem>? Charges);

internal sealed record ChargeItem(string? ChargeId, string? CustomerId, int AmountCents, string? Reference, string? Status);
