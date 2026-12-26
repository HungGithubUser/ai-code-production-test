namespace BookingService;

using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Serialization;

internal enum ChargeOutcomeKind
{
    Success,
    Declined,
    KeyInUse,
    NetworkError,
    Error
}

internal sealed record ChargeOutcome(ChargeOutcomeKind Kind, string? ChargeId);

internal sealed class PaymentClient(HttpClient http)
{
    public async Task<ChargeOutcome> ChargeAsync(
        string customerId,
        int    amountCents,
        string reference,
        string idempotencyKey,
        CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "charges")
        {
            Content = JsonContent.Create(new
            {
                customerId,
                amountCents,
                reference
            })
        };
        req.Headers.TryAddWithoutValidation("Idempotency-Key", idempotencyKey);

        HttpResponseMessage resp;
        try
        {
            resp = await http.SendAsync(req, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException)
        {
            return new ChargeOutcome(ChargeOutcomeKind.NetworkError, null);
        }

        using (resp)
        {
            switch (resp.StatusCode)
            {
                case HttpStatusCode.Created:
                {
                    var body = await resp.Content.ReadFromJsonAsync<ChargeSuccessBody>(ct);
                    return new ChargeOutcome(ChargeOutcomeKind.Success, body?.ChargeId);
                }
                case HttpStatusCode.PaymentRequired:
                    return new ChargeOutcome(ChargeOutcomeKind.Declined, null);

                case HttpStatusCode.Conflict:
                    return new ChargeOutcome(ChargeOutcomeKind.KeyInUse, null);

                default:
                    return new ChargeOutcome(ChargeOutcomeKind.Error, null);
            }
        }
    }

    private sealed class ChargeSuccessBody
    {
        [JsonPropertyName("chargeId")]
        public string ChargeId { get; set; } = "";
    }
}
