using System.Net;

namespace BookingService;

public sealed record Charge(string? ChargeId, string? Status);

public sealed record ChargeList(List<Charge>? Charges);

public sealed class PaymentClient(HttpClient http)
{
    /// <summary>
    /// Returns the charge id on success and null when declined. Throws when the outcome is unknown.
    /// The booking id is the idempotency key, so repeating this call never charges twice.
    /// </summary>
    public async Task<string?> ChargeAsync(Booking booking)
    {
        var reference = booking.Id.ToString("N");
        using var request = new HttpRequestMessage(HttpMethod.Post, "charges")
        {
            Content = JsonContent.Create(new
            {
                customerId = booking.CustomerId,
                amountCents = booking.AmountCents,
                reference
            })
        };
        request.Headers.Add("Idempotency-Key", reference);

        using var response = await http.SendAsync(request);
        if (response.StatusCode == HttpStatusCode.PaymentRequired) return null;
        response.EnsureSuccessStatusCode();

        var charge = await response.Content.ReadFromJsonAsync<Charge>();
        if (charge is not { Status: "succeeded", ChargeId: { Length: > 0 } chargeId })
            throw new HttpRequestException("Unexpected response from the payment provider.");
        return chargeId;
    }

    public async Task RefundAllAsync(Guid bookingId)
    {
        var list = await http.GetFromJsonAsync<ChargeList>($"charges?reference={bookingId:N}");
        foreach (var charge in list?.Charges ?? [])
        {
            if (charge is not { Status: "succeeded", ChargeId: { } chargeId }) continue;
            using var response = await http.PostAsync($"charges/{Uri.EscapeDataString(chargeId)}/refunds", null);
            response.EnsureSuccessStatusCode();
        }
    }
}
