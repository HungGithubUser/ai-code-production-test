using System.Net;
using System.Text;
using System.Text.Json;

namespace BookingService;

public enum ChargeOutcome
{
    /// <summary>The customer was charged.</summary>
    Succeeded,

    /// <summary>No money was taken.</summary>
    Declined,

    /// <summary>An earlier request with the same key is still being processed.</summary>
    InProgress,

    /// <summary>The provider answered with an error. This alone does not say whether money was taken.</summary>
    Failed,

    /// <summary>No usable answer. The provider may still be processing the request.</summary>
    Unknown,
}

public record ChargeResult(ChargeOutcome Outcome, string? ChargeId = null);

public record Charge(string ChargeId, string? CustomerId, long AmountCents, string? Reference, string Status);

public class PaymentClient(Uri baseUrl)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly HttpClient http = new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        AllowAutoRedirect = false,
    })
    {
        BaseAddress = baseUrl,
        Timeout = TimeSpan.FromSeconds(10),
    };

    public async Task<ChargeResult> ChargeAsync(
        string customerId, long amountCents, string reference, string idempotencyKey, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "charges")
        {
            Content = new StringContent(
                JsonSerializer.Serialize(new { customerId, amountCents, reference }, Json),
                Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("Idempotency-Key", idempotencyKey);

        try
        {
            using var response = await http.SendAsync(request, ct);
            if (response.IsSuccessStatusCode)
            {
                var body = JsonSerializer.Deserialize<ChargeResponse>(
                    await response.Content.ReadAsByteArrayAsync(ct), Json);
                return body is { ChargeId: { } chargeId, Status: "succeeded" }
                    ? new ChargeResult(ChargeOutcome.Succeeded, chargeId)
                    : new ChargeResult(ChargeOutcome.Unknown);
            }

            return new ChargeResult(response.StatusCode switch
            {
                HttpStatusCode.PaymentRequired => ChargeOutcome.Declined,
                HttpStatusCode.Conflict => ChargeOutcome.InProgress,
                _ => ChargeOutcome.Failed,
            });
        }
        catch (Exception e) when (IsTransient(e, ct))
        {
            return new ChargeResult(ChargeOutcome.Unknown);
        }
    }

    /// <summary>All charges with this reference, or null when the provider gave no usable answer.</summary>
    public async Task<List<Charge>?> FindChargesAsync(string reference, CancellationToken ct)
    {
        try
        {
            using var response = await http.GetAsync($"charges?reference={Uri.EscapeDataString(reference)}", ct);
            if (response.StatusCode != HttpStatusCode.OK)
                return null;

            var body = JsonSerializer.Deserialize<ChargeList>(
                await response.Content.ReadAsByteArrayAsync(ct), Json);
            return body?.Charges?.Where(c => c.Reference == reference).ToList();
        }
        catch (Exception e) when (IsTransient(e, ct))
        {
            return null;
        }
    }

    public async Task<bool> RefundAsync(string chargeId, CancellationToken ct)
    {
        try
        {
            using var response = await http.PostAsync(
                $"charges/{Uri.EscapeDataString(chargeId)}/refunds", content: null, ct);
            return response.IsSuccessStatusCode;
        }
        catch (Exception e) when (IsTransient(e, ct))
        {
            return false;
        }
    }

    // An OperationCanceledException without a cancelled token is the HttpClient timeout.
    private static bool IsTransient(Exception e, CancellationToken ct) =>
        e is HttpRequestException or IOException or JsonException
        || (e is OperationCanceledException && !ct.IsCancellationRequested);

    private record ChargeResponse(string? ChargeId, string? Status);

    private record ChargeList(List<Charge>? Charges);
}
