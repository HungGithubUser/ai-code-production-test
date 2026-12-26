using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace BookingService.Payments;

public enum ChargeStatus { Succeeded, Declined, Unknown }

// Unknown means the outcome could not be determined (timeout, network error, 5xx). The caller must not assume either result.
public sealed record ChargeResult(ChargeStatus Status, string? ChargeId);

public enum LookupStatus { Paid, NotPaid, Unknown }

public sealed record LookupResult(LookupStatus Status, string? ChargeId);

public sealed class PaymentProvider(IHttpClientFactory httpFactory, ILogger<PaymentProvider> log)
{
    public const string ClientName = "payments";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<ChargeResult> ChargeAsync(string customerId, int amountCents, string reference, string idempotencyKey)
    {
        var http = httpFactory.CreateClient(ClientName);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "charges")
            {
                Content = JsonContent.Create(new ChargeRequest(customerId, amountCents, reference), options: Json),
            };
            request.Headers.Add("Idempotency-Key", idempotencyKey);

            using var response = await http.SendAsync(request);

            if (response.StatusCode == HttpStatusCode.PaymentRequired)
                return new ChargeResult(ChargeStatus.Declined, null);

            if (response.StatusCode == HttpStatusCode.Created)
            {
                var created = await response.Content.ReadFromJsonAsync<ChargeCreated>(Json);
                if (created is not null && created.Status == "succeeded" && !string.IsNullOrEmpty(created.ChargeId))
                    return new ChargeResult(ChargeStatus.Succeeded, created.ChargeId);
            }

            log.LogWarning("Payment provider answered {StatusCode} for charge key {IdempotencyKey}",
                (int)response.StatusCode, idempotencyKey);
            return new ChargeResult(ChargeStatus.Unknown, null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            // TaskCanceledException is how HttpClient reports its timeout.
            log.LogWarning(ex, "Charge for key {IdempotencyKey} has an unknown outcome", idempotencyKey);
            return new ChargeResult(ChargeStatus.Unknown, null);
        }
    }

    // Looks up the succeeded charge, if any, that was made with the given reference.
    public async Task<LookupResult> FindPaidChargeAsync(string reference)
    {
        var http = httpFactory.CreateClient(ClientName);
        try
        {
            using var response = await http.GetAsync($"charges?reference={Uri.EscapeDataString(reference)}");
            if (!response.IsSuccessStatusCode)
                return new LookupResult(LookupStatus.Unknown, null);

            var list = await response.Content.ReadFromJsonAsync<ChargeList>(Json);
            var paid = list?.Charges?.FirstOrDefault(c => c.Status == "succeeded");
            return paid is null
                ? new LookupResult(LookupStatus.NotPaid, null)
                : new LookupResult(LookupStatus.Paid, paid.ChargeId);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            log.LogWarning(ex, "Charge lookup for reference {Reference} failed", reference);
            return new LookupResult(LookupStatus.Unknown, null);
        }
    }
}

public sealed record ChargeRequest(string CustomerId, int AmountCents, string Reference);

public sealed record ChargeCreated(string ChargeId, string Status);

public sealed record ChargeList(IReadOnlyList<ProviderCharge>? Charges);

public sealed record ProviderCharge(string ChargeId, string CustomerId, int AmountCents, string Reference, string Status);
