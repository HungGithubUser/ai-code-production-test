using System.Net;
using System.Text;
using System.Text.Json;

namespace BookingService;

public enum ChargeOutcome
{
    Succeeded,
    Declined,

    /// <summary>An earlier request with the same key is still being processed.</summary>
    InProgress,

    /// <summary>The provider answered with an error; this answer may be saved for the key.</summary>
    Error,

    /// <summary>No usable answer; the customer may or may not have been charged.</summary>
    NoAnswer
}

public sealed record ChargeAnswer(ChargeOutcome Outcome, string? ChargeId = null);

/// <summary>Client for the payment provider's HTTP API. Failures are return values, not exceptions.</summary>
public sealed class PaymentProvider(Uri baseUrl)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly HttpClient http = new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        AllowAutoRedirect = false
    })
    {
        BaseAddress = baseUrl,
        Timeout = TimeSpan.FromSeconds(10)
    };

    public async Task<ChargeAnswer> ChargeAsync(string customerId, long amountCents, string reference, string idempotencyKey)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "charges");
            request.Headers.Add("Idempotency-Key", idempotencyKey);
            request.Content = new StringContent(
                JsonSerializer.Serialize(new { customerId, amountCents, reference }, Json),
                Encoding.UTF8, "application/json");

            using var response = await http.SendAsync(request);
            if (response.IsSuccessStatusCode)
            {
                var charge = JsonSerializer.Deserialize<Charge>(await response.Content.ReadAsStringAsync(), Json);
                return charge is { ChargeId: { Length: > 0 } chargeId, Status: "succeeded" }
                    ? new ChargeAnswer(ChargeOutcome.Succeeded, chargeId)
                    : new ChargeAnswer(ChargeOutcome.NoAnswer);
            }

            return new ChargeAnswer(response.StatusCode switch
            {
                HttpStatusCode.PaymentRequired => ChargeOutcome.Declined,
                HttpStatusCode.Conflict => ChargeOutcome.InProgress,
                _ => ChargeOutcome.Error
            });
        }
        catch (Exception ex) when (IsCommunicationFailure(ex))
        {
            return new ChargeAnswer(ChargeOutcome.NoAnswer);
        }
    }

    /// <summary>Ids of the charges with this reference that are not refunded; null when that cannot be determined.</summary>
    public async Task<IReadOnlyList<string>?> FindChargesAsync(string reference)
    {
        try
        {
            using var response = await http.GetAsync($"charges?reference={Uri.EscapeDataString(reference)}");
            if (response.StatusCode != HttpStatusCode.OK)
                return null;

            var list = JsonSerializer.Deserialize<ChargeList>(await response.Content.ReadAsStringAsync(), Json);
            return list?.Charges?
                .Where(c => c.Reference == reference && c.Status == "succeeded" && c.ChargeId is not null)
                .Select(c => c.ChargeId!)
                .ToList();
        }
        catch (Exception ex) when (IsCommunicationFailure(ex))
        {
            return null;
        }
    }

    public async Task<bool> RefundAsync(string chargeId)
    {
        try
        {
            using var response = await http.PostAsync($"charges/{Uri.EscapeDataString(chargeId)}/refunds", content: null);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex) when (IsCommunicationFailure(ex))
        {
            return false;
        }
    }

    // HttpClient reports a timeout as OperationCanceledException.
    private static bool IsCommunicationFailure(Exception ex) =>
        ex is HttpRequestException or OperationCanceledException or IOException or JsonException;

    private sealed record Charge(string? ChargeId, string? Reference, string? Status);

    private sealed record ChargeList(List<Charge>? Charges);
}
