using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BookingService;

public enum ChargeOutcome { Succeeded, Declined, Error }

public record ChargeResult(ChargeOutcome Outcome, string? ChargeId);

public class PaymentClient
{
    private readonly HttpClient _http;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public PaymentClient(HttpClient http) => _http = http;

    public async Task<ChargeResult> ChargeAsync(
        string customerId, int amountCents, string reference, string idempotencyKey,
        CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "charges")
        {
            Content = JsonContent.Create(new { customerId, amountCents, reference })
        };
        request.Headers.TryAddWithoutValidation("Idempotency-Key", idempotencyKey);

        try
        {
            using var response = await _http.SendAsync(request, ct);

            if (response.StatusCode == HttpStatusCode.Created)
            {
                var body = await response.Content.ReadFromJsonAsync<ChargeCreatedBody>(JsonOpts, ct);
                if (body?.Status == "succeeded" && body.ChargeId is not null)
                    return new ChargeResult(ChargeOutcome.Succeeded, body.ChargeId);
                return new ChargeResult(ChargeOutcome.Error, null);
            }

            if (response.StatusCode == HttpStatusCode.PaymentRequired)
                return new ChargeResult(ChargeOutcome.Declined, null);

            return new ChargeResult(ChargeOutcome.Error, null);
        }
        catch (Exception)
        {
            return new ChargeResult(ChargeOutcome.Error, null);
        }
    }

    public async Task<string?> FindSucceededChargeIdAsync(string reference, CancellationToken ct = default)
    {
        try
        {
            using var response = await _http.GetAsync(
                $"charges?reference={Uri.EscapeDataString(reference)}", ct);

            if (!response.IsSuccessStatusCode) return null;

            var body = await response.Content.ReadFromJsonAsync<ChargesListBody>(JsonOpts, ct);
            return body?.Charges?.FirstOrDefault(c => c.Status == "succeeded")?.ChargeId;
        }
        catch
        {
            return null;
        }
    }

    private record ChargeCreatedBody(string? ChargeId, string? Status);
    private record ChargeItem(string? ChargeId, string? Status);
    private record ChargesListBody(ChargeItem[]? Charges);
}
