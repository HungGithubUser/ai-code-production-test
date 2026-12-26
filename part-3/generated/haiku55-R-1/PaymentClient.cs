using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

public enum ChargeOutcome
{
    /// <summary>The provider charged the customer (201 succeeded).</summary>
    Succeeded,
    /// <summary>The provider declined the card (402). No money was taken.</summary>
    Declined,
    /// <summary>Another request with this key is still running at the provider (409). Outcome unknown yet.</summary>
    InFlight,
    /// <summary>The provider answered 500. It saves this answer, so the key will keep returning it.</summary>
    ProviderError,
    /// <summary>Timeout, connection loss or any other answer. The outcome is not known.</summary>
    Unknown,
}

public sealed record ChargeAttempt(ChargeOutcome Outcome, string? ChargeId = null);

public sealed class PaymentClient
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly HttpClient _http;

    public PaymentClient(HttpClient http)
    {
        _http = http;
    }

    public async Task<ChargeAttempt> ChargeAsync(string idempotencyKey, string customerId, int amountCents, string reference)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "charges")
            {
                Content = JsonContent.Create(
                    new ChargeRequest(customerId, amountCents, reference),
                    options: JsonOptions),
            };
            request.Headers.Add("Idempotency-Key", idempotencyKey);

            using var response = await _http.SendAsync(request);
            var body = await response.Content.ReadAsStringAsync();
            return Interpret(response.StatusCode, body);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            // Timeout or lost connection: the provider may still be processing this key.
            return new ChargeAttempt(ChargeOutcome.Unknown);
        }
    }

    /// <summary>
    /// Returns the id of a succeeded charge with this reference, or null.
    /// Throws on transport or HTTP errors, so the caller can tell "none" from "unknown".
    /// </summary>
    public async Task<string?> FindSucceededChargeIdAsync(string reference)
    {
        using var response = await _http.GetAsync($"charges?reference={Uri.EscapeDataString(reference)}");
        response.EnsureSuccessStatusCode();

        var payload = await response.Content.ReadFromJsonAsync<ChargeListResponse>(JsonOptions);
        return payload?.Charges?.FirstOrDefault(c => c.Status == "succeeded")?.ChargeId;
    }

    private static ChargeAttempt Interpret(HttpStatusCode status, string body)
    {
        var code = (int)status;
        var error = ReadField(body, "error");

        if (code == 201 && ReadField(body, "status") == "succeeded" && ReadField(body, "chargeId") is { } chargeId)
        {
            return new ChargeAttempt(ChargeOutcome.Succeeded, chargeId);
        }
        if (code == 402 && error == "card_declined")
        {
            return new ChargeAttempt(ChargeOutcome.Declined);
        }
        if (code == 409 && error == "idempotency_key_in_use")
        {
            return new ChargeAttempt(ChargeOutcome.InFlight);
        }
        if (code == 500)
        {
            return new ChargeAttempt(ChargeOutcome.ProviderError);
        }
        return new ChargeAttempt(ChargeOutcome.Unknown);
    }

    private static string? ReadField(string body, string name)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty(name, out var value)
                && value.ValueKind == JsonValueKind.String)
            {
                return value.GetString();
            }
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public sealed record ChargeRequest(string CustomerId, int AmountCents, string Reference);

    public sealed record ChargeListResponse(List<ChargeRecord>? Charges);

    public sealed record ChargeRecord(string ChargeId, string CustomerId, int AmountCents, string Reference, string Status);
}
