using System.Net;

namespace BookingService;

public class PaymentClient(HttpClient http)
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private record Charge(string? ChargeId, string? Status);

    private record ChargeList(List<Charge>? Charges);

    /// <summary>Returns the id of the succeeded charge with this reference, or null if there is none.</summary>
    public async Task<string?> FindSucceededChargeAsync(string reference)
    {
        var list = await http.GetFromJsonAsync<ChargeList>($"charges?reference={Uri.EscapeDataString(reference)}");
        if (list?.Charges is null)
            throw new HttpRequestException("Payment provider returned no charge list.");
        return list.Charges.FirstOrDefault(c => c.Status == "succeeded")?.ChargeId;
    }

    /// <summary>
    /// Returns the charge id on success and null on a decline. Throws when the outcome is unknown.
    /// </summary>
    public async Task<string?> ChargeAsync(string customerId, long amountCents, string reference, string idempotencyKey)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "charges")
        {
            Content = JsonContent.Create(new { customerId, amountCents, reference })
        };
        request.Headers.Add("Idempotency-Key", idempotencyKey);

        using var response = await http.SendAsync(request);
        if (response.StatusCode == HttpStatusCode.PaymentRequired)
            return null;
        response.EnsureSuccessStatusCode();

        var charge = await response.Content.ReadFromJsonAsync<Charge>();
        return charge is { Status: "succeeded", ChargeId: { } chargeId }
            ? chargeId
            : throw new HttpRequestException("Payment provider returned an unexpected charge response.");
    }
}
