using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace BookingService;

/// <summary>
/// The payment provider could not give a definite answer (timeout, 5xx, 409 in use, unreadable body, ...).
/// The charge may or may not have happened; the caller must leave the booking pending.
/// </summary>
public sealed class PaymentUnavailableException : Exception
{
    public PaymentUnavailableException(string message, Exception? inner = null) : base(message, inner)
    {
    }
}

public sealed record ChargeResult(bool Succeeded, string? ChargeId);

public sealed class PaymentClient(HttpClient http)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// Charges the customer. Returns Succeeded or Declined (402 card_declined).
    /// Throws PaymentUnavailableException for every other outcome.
    /// </summary>
    public async Task<ChargeResult> ChargeAsync(
        string idempotencyKey, string customerId, long amountCents, string reference, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "charges")
        {
            Content = JsonContent.Create(new ChargeRequest(customerId, amountCents, reference), options: Json),
        };
        request.Headers.Add("Idempotency-Key", idempotencyKey);

        using var response = await SendAsync(request, ct);

        if (response.StatusCode == HttpStatusCode.Created)
        {
            var body = await ReadAsync<ChargeCreatedBody>(response, ct);
            if (body is { Status: "succeeded" } && !string.IsNullOrEmpty(body.ChargeId))
            {
                return new ChargeResult(true, body.ChargeId);
            }
            throw new PaymentUnavailableException("Charge returned 201 with an unexpected body.");
        }

        if (response.StatusCode == HttpStatusCode.PaymentRequired)
        {
            var body = await ReadAsync<ErrorBody>(response, ct);
            if (body?.Error == "card_declined")
            {
                return new ChargeResult(false, null);
            }
        }

        throw new PaymentUnavailableException($"Charge returned HTTP {(int)response.StatusCode}.");
    }

    /// <summary>Returns the ids of all succeeded (not refunded) charges with this reference, sorted.</summary>
    public async Task<List<string>> FindSucceededChargeIdsAsync(string reference, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Get, $"charges?reference={Uri.EscapeDataString(reference)}");

        using var response = await SendAsync(request, ct);
        if (response.StatusCode != HttpStatusCode.OK)
        {
            throw new PaymentUnavailableException($"Charge lookup returned HTTP {(int)response.StatusCode}.");
        }

        var body = await ReadAsync<ChargeListBody>(response, ct);
        return (body?.Charges ?? new List<ChargeItem>())
            .Where(c => c.Status == "succeeded" && !string.IsNullOrEmpty(c.ChargeId))
            .Select(c => c.ChargeId!)
            .OrderBy(id => id, StringComparer.Ordinal)
            .ToList();
    }

    public async Task RefundAsync(string chargeId, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Post, $"charges/{Uri.EscapeDataString(chargeId)}/refunds");

        using var response = await SendAsync(request, ct);
        if (response.StatusCode != HttpStatusCode.Created)
        {
            throw new PaymentUnavailableException($"Refund returned HTTP {(int)response.StatusCode}.");
        }
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        try
        {
            return await http.SendAsync(request, ct);
        }
        catch (HttpRequestException ex)
        {
            throw new PaymentUnavailableException("Payment provider unreachable.", ex);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            // HttpClient timeout.
            throw new PaymentUnavailableException("Payment provider timed out.", ex);
        }
    }

    private static async Task<T?> ReadAsync<T>(HttpResponseMessage response, CancellationToken ct) where T : class
    {
        try
        {
            return await response.Content.ReadFromJsonAsync<T>(Json, ct);
        }
        catch (Exception ex) when (ex is JsonException or HttpRequestException or NotSupportedException)
        {
            throw new PaymentUnavailableException("Payment provider sent an unreadable body.", ex);
        }
    }

    // ---- wire DTOs ----

    private sealed record ChargeRequest(string CustomerId, long AmountCents, string Reference);

    private sealed record ChargeCreatedBody(string? ChargeId, string? Status);

    private sealed record ErrorBody(string? Error);

    private sealed record ChargeListBody(List<ChargeItem>? Charges);

    private sealed record ChargeItem(string? ChargeId, string? Status);
}
