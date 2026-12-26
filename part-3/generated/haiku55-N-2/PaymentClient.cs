using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

// Raised when the provider's answer is unknown (no answer, timeout, 5xx, unexpected body).
// The caller must not assume the charge did or did not happen.
public sealed class PaymentUnavailableException(string message, Exception? inner = null) : Exception(message, inner)
{
}

// Succeeded = false means the provider declined the card: no money was taken.
public sealed record ChargeResult(bool Succeeded, string ChargeId);

public sealed record ProviderCharge(string ChargeId, string CustomerId, int AmountCents, string Reference, string Status);

public sealed class PaymentClient(HttpClient http)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public sealed record ChargeRequest(string CustomerId, int AmountCents, string Reference);
    public sealed record ChargeCreated(string ChargeId, string Status);
    public sealed record ProviderErrorBody(string? Error);
    public sealed record ProviderChargeList(List<ProviderCharge> Charges);

    public async Task<ChargeResult> ChargeAsync(
        string customerId, int amountCents, string reference, string idempotencyKey, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "charges")
        {
            Content = JsonContent.Create(new ChargeRequest(customerId, amountCents, reference), options: Json),
        };
        request.Headers.Add("Idempotency-Key", idempotencyKey);

        var (status, body) = await SendAsync(request, ct);

        if (status == HttpStatusCode.Created)
        {
            var created = Parse<ChargeCreated>(body);
            if (created is { Status: "succeeded", ChargeId: not null and not "" })
            {
                return new ChargeResult(true, created.ChargeId);
            }

            throw new PaymentUnavailableException("Provider returned an unexpected charge body.");
        }

        if (status == HttpStatusCode.PaymentRequired
            && Parse<ProviderErrorBody>(body)?.Error == "card_declined")
        {
            return new ChargeResult(false, string.Empty);
        }

        throw Unexpected(status);
    }

    public async Task<IReadOnlyList<ProviderCharge>> FindChargesAsync(string reference, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Get, "charges?reference=" + Uri.EscapeDataString(reference));

        var (status, body) = await SendAsync(request, ct);
        if (status != HttpStatusCode.OK)
        {
            throw Unexpected(status);
        }

        var list = Parse<ProviderChargeList>(body);
        if (list?.Charges is null)
        {
            throw new PaymentUnavailableException("Provider returned an unreadable charge list.");
        }

        return list.Charges;
    }

    public async Task RefundAsync(string chargeId, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Post, $"charges/{Uri.EscapeDataString(chargeId)}/refunds");

        var (status, _) = await SendAsync(request, ct);
        if (status != HttpStatusCode.Created)
        {
            throw Unexpected(status);
        }
    }

    private async Task<(HttpStatusCode Status, string Body)> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        try
        {
            using var response = await http.SendAsync(request, ct);
            var body = await response.Content.ReadAsStringAsync(ct);
            return (response.StatusCode, body);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
        {
            throw new PaymentUnavailableException("Payment provider did not answer.", ex);
        }
    }

    private static T? Parse<T>(string body) where T : class
    {
        try
        {
            return JsonSerializer.Deserialize<T>(body, Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static PaymentUnavailableException Unexpected(HttpStatusCode status) =>
        new($"Payment provider answered with unexpected status {(int)status}.");
}
