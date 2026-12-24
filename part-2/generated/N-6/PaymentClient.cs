using System.Net;

namespace BookingService;

public sealed record Charge(string ChargeId, string Status);

public sealed class PaymentClient(HttpClient http)
{
    /// <summary>
    /// Charges for a booking, at most once however often it is called: the booking id is the
    /// provider's idempotency key. Returns null when the card is declined, and throws when
    /// the outcome is unknown.
    /// </summary>
    public async Task<Charge?> ChargeAsync(Booking booking)
    {
        var reference = booking.Id.ToString();
        using var request = new HttpRequestMessage(HttpMethod.Post, "charges")
        {
            Content = JsonContent.Create(new
            {
                customerId = booking.CustomerId,
                amountCents = booking.AmountCents,
                reference,
            }),
        };
        request.Headers.Add("Idempotency-Key", reference);

        using var response = await http.SendAsync(request);
        if (response.StatusCode == HttpStatusCode.PaymentRequired)
        {
            return null;
        }

        response.EnsureSuccessStatusCode();
        var charge = await response.Content.ReadFromJsonAsync<Charge>();
        return charge is { Status: "succeeded", ChargeId: not null }
            ? charge
            : throw new InvalidOperationException("Unexpected answer from the payment provider.");
    }

    public async Task RefundAllAsync(Guid bookingId)
    {
        var list = await http.GetFromJsonAsync<ChargeList>($"charges?reference={bookingId}")
            ?? throw new InvalidOperationException("Empty answer from the payment provider.");

        foreach (var charge in list.Charges.Where(c => c.Status == "succeeded"))
        {
            using var response = await http.PostAsync(
                $"charges/{Uri.EscapeDataString(charge.ChargeId)}/refunds", content: null);
            response.EnsureSuccessStatusCode();
        }
    }

    private sealed record ChargeList(List<Charge> Charges);
}
