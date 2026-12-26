using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace BookingService;

public enum ChargeOutcome
{
    Succeeded,
    Declined,
    /// <summary>Another request with the same key is still being processed.</summary>
    InProgress,
    /// <summary>The provider gave another answer, which it may repeat for this key.</summary>
    Failed,
    /// <summary>No usable answer; the customer may or may not have been charged.</summary>
    Unknown
}

public sealed record ChargeResult(ChargeOutcome Outcome, string? ChargeId = null, HttpStatusCode? StatusCode = null);

public sealed class PaymentUnavailableException(string message, Exception? inner = null) : Exception(message, inner);

public sealed class PaymentClient(string baseUrl) : IDisposable
{
    private readonly string _baseUrl = baseUrl.TrimEnd('/');

    private readonly HttpClient _http = new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    })
    {
        Timeout = TimeSpan.FromSeconds(10)
    };

    public async Task<ChargeResult> ChargeAsync(
        string customerId, long amountCents, string reference, string idempotencyKey, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{_baseUrl}/charges");
        request.Headers.Add("Idempotency-Key", idempotencyKey);
        request.Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(
            new { customerId, amountCents, reference }, JsonSerializerOptions.Web));
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");

        try
        {
            using var response = await _http.SendAsync(request, ct);
            switch (response.StatusCode)
            {
                case HttpStatusCode.Created:
                    var charge = await ReadAsync<ChargeDto>(response, ct);
                    return charge is { ChargeId: { } chargeId, Status: "succeeded" }
                        ? new ChargeResult(ChargeOutcome.Succeeded, chargeId)
                        : new ChargeResult(ChargeOutcome.Unknown);
                case HttpStatusCode.PaymentRequired:
                    return new ChargeResult(ChargeOutcome.Declined);
                case HttpStatusCode.Conflict:
                    return new ChargeResult(ChargeOutcome.InProgress);
                default:
                    return new ChargeResult(ChargeOutcome.Failed, StatusCode: response.StatusCode);
            }
        }
        catch (Exception e) when (IsTransportFailure(e))
        {
            return new ChargeResult(ChargeOutcome.Unknown);
        }
    }

    /// <summary>
    /// Ids of the charges with this reference that were not refunded, in a stable order.
    /// </summary>
    /// <exception cref="PaymentUnavailableException">The provider gave no usable answer.</exception>
    public async Task<List<string>> FindChargesAsync(string reference, CancellationToken ct)
    {
        try
        {
            using var response = await _http.GetAsync(
                $"{_baseUrl}/charges?reference={Uri.EscapeDataString(reference)}", ct);
            if (response.StatusCode != HttpStatusCode.OK)
                throw new PaymentUnavailableException($"Charge lookup answered {(int)response.StatusCode}.");

            var list = await ReadAsync<ChargeListDto>(response, ct);
            if (list?.Charges is null)
                throw new PaymentUnavailableException("Charge lookup answered without a list of charges.");

            return list.Charges
                .Where(c => c.Reference == reference && c.Status == "succeeded" && c.ChargeId is not null)
                .Select(c => c.ChargeId!)
                .Order(StringComparer.Ordinal)
                .ToList();
        }
        catch (Exception e) when (IsTransportFailure(e))
        {
            throw new PaymentUnavailableException("Charge lookup failed.", e);
        }
    }

    /// <exception cref="PaymentUnavailableException">The refund is not known to have succeeded.</exception>
    public async Task RefundAsync(string chargeId, CancellationToken ct)
    {
        try
        {
            using var response = await _http.PostAsync(
                $"{_baseUrl}/charges/{Uri.EscapeDataString(chargeId)}/refunds", null, ct);
            if (!response.IsSuccessStatusCode)
                throw new PaymentUnavailableException($"Refund answered {(int)response.StatusCode}.");
        }
        catch (Exception e) when (IsTransportFailure(e))
        {
            throw new PaymentUnavailableException("Refund failed.", e);
        }
    }

    public void Dispose() => _http.Dispose();

    private static async Task<T?> ReadAsync<T>(HttpResponseMessage response, CancellationToken ct) =>
        JsonSerializer.Deserialize<T>(await response.Content.ReadAsByteArrayAsync(ct), JsonSerializerOptions.Web);

    private static bool IsTransportFailure(Exception e) =>
        e is HttpRequestException or OperationCanceledException or IOException or JsonException;

    private sealed record ChargeDto(string? ChargeId, string? Reference, string? Status);

    private sealed record ChargeListDto(List<ChargeDto>? Charges);
}
