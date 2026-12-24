using System.Net;

namespace BookingService;

public sealed record Charge(
    string ChargeId, string Status, string? CustomerId = null, long AmountCents = 0, string? Reference = null);

/// <summary>
/// The payment provider. The booking id is used both as the Idempotency-Key and as the reference.
/// Any answer that does not say clearly what happened to the money throws.
/// </summary>
public sealed class PaymentClient(HttpClient http)
{
    private const string Succeeded = "succeeded";

    /// <returns>The successful charge, or null when the card was declined.</returns>
    public async Task<Charge?> ChargeAsync(Booking booking)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "charges")
        {
            Content = JsonContent.Create(new
            {
                customerId = booking.CustomerId,
                amountCents = booking.AmountCents,
                reference = booking.Id
            })
        };
        request.Headers.Add("Idempotency-Key", booking.Id);

        using var response = await http.SendAsync(request);
        if (response.StatusCode == HttpStatusCode.PaymentRequired)
        {
            return null;
        }

        response.EnsureSuccessStatusCode();
        var charge = await response.Content.ReadFromJsonAsync<Charge>();
        return charge is { ChargeId: not null, Status: Succeeded }
            ? charge
            : throw new InvalidOperationException($"Unexpected charge response for booking {booking.Id}.");
    }

    public async Task<List<Charge>> FindSucceededAsync(string reference)
    {
        var result = await http.GetFromJsonAsync<ChargeList>($"charges?reference={Uri.EscapeDataString(reference)}");
        var charges = result?.Charges
            ?? throw new InvalidOperationException($"Unexpected charge list for reference {reference}.");
        return charges.Where(c => c.Reference == reference && c.Status == Succeeded).ToList();
    }

    public async Task RefundAsync(string chargeId)
    {
        using var response = await http.PostAsync($"charges/{Uri.EscapeDataString(chargeId)}/refunds", null);
        response.EnsureSuccessStatusCode();
    }

    private sealed record ChargeList(List<Charge>? Charges);
}
