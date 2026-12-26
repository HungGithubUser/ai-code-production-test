using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

public enum ChargeKind
{
    Succeeded,
    Declined,   // provider said card_declined: no money taken, final
    ServerError, // provider answered 5xx: that answer is saved under the key, so the key is finished
    Unknown,    // timeout, 409 in use, malformed answer: outcome not known
}

public sealed record ChargeAttempt(ChargeKind Kind, string? ChargeId = null);

// Thin wrapper over the payment provider. It never retries: BookingEngine decides what to do next.
public sealed class PaymentClient(HttpClient http, ILogger<PaymentClient> log)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<ChargeAttempt> ChargeAsync(
        string idempotencyKey, string customerId, int amountCents, string reference, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "charges")
        {
            Content = JsonContent.Create(new { customerId, amountCents, reference }, options: Json),
        };
        request.Headers.Add("Idempotency-Key", idempotencyKey);

        try
        {
            using var response = await http.SendAsync(request, ct);

            if (response.StatusCode == HttpStatusCode.Created)
            {
                var created = await response.Content.ReadFromJsonAsync<ChargeCreated>(Json, ct);
                if (created is { Status: "succeeded", ChargeId: not null })
                    return new ChargeAttempt(ChargeKind.Succeeded, created.ChargeId);
                return new ChargeAttempt(ChargeKind.Unknown);
            }

            if (response.StatusCode == HttpStatusCode.PaymentRequired)
            {
                var error = await ReadErrorAsync(response, ct);
                return error == "card_declined"
                    ? new ChargeAttempt(ChargeKind.Declined)
                    : new ChargeAttempt(ChargeKind.Unknown);
            }

            return (int)response.StatusCode >= 500
                ? new ChargeAttempt(ChargeKind.ServerError)
                : new ChargeAttempt(ChargeKind.Unknown);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // Timeout, connection failure or unreadable body: the charge may or may not have happened.
            log.LogWarning(ex, "No usable answer from payment provider for key {Key}", idempotencyKey);
            return new ChargeAttempt(ChargeKind.Unknown);
        }
    }

    // Returns the chargeId of a succeeded charge stored under this reference, or null if there is none.
    // Throws when the provider cannot be asked or answers something unexpected. Callers must not charge then.
    public async Task<string?> FindSucceededChargeIdAsync(string reference, CancellationToken ct)
    {
        using var response = await http.GetAsync($"charges?reference={Uri.EscapeDataString(reference)}", ct);
        response.EnsureSuccessStatusCode();

        var list = await response.Content.ReadFromJsonAsync<ChargeList>(Json, ct)
            ?? throw new InvalidOperationException("Empty response from charge lookup.");
        var charges = list.Charges
            ?? throw new InvalidOperationException("Charge lookup response has no 'charges' array.");

        var succeeded = charges.FirstOrDefault(c => c.Status == "succeeded");
        if (succeeded is null)
            return null;
        return succeeded.ChargeId ?? throw new InvalidOperationException("Succeeded charge without chargeId.");
    }

    private static async Task<string?> ReadErrorAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            return (await response.Content.ReadFromJsonAsync<ErrorBody>(Json, ct))?.Error;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private sealed class ChargeCreated
    {
        public string? ChargeId { get; set; }
        public string? Status { get; set; }
    }

    private sealed class ChargeList
    {
        public List<ChargeItem>? Charges { get; set; }
    }

    private sealed class ChargeItem
    {
        public string? ChargeId { get; set; }
        public string? Status { get; set; }
    }

    private sealed class ErrorBody
    {
        public string? Error { get; set; }
    }
}
