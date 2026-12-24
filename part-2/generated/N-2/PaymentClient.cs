using System.Net;

namespace BookingService;

/// <param name="ChargeId">Null when the payment was declined.</param>
public sealed record ChargeResult(string? ChargeId)
{
    public bool Succeeded => ChargeId is not null;
}

public sealed class PaymentClient(HttpClient http)
{
    private sealed record ChargeResponse(string? ChargeId, string? Status);

    /// <summary>
    /// Charges for a booking. Safe to repeat: the booking id is the provider's idempotency key.
    /// Throws if the outcome is unknown.
    /// </summary>
    public async Task<ChargeResult> ChargeAsync(Booking booking)
    {
        var reference = booking.Id.ToString();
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

        if (response.StatusCode == HttpStatusCode.PaymentRequired)
            return new ChargeResult((string?)null);

        if (response.StatusCode == HttpStatusCode.Created)
        {
            var charge = await response.Content.ReadFromJsonAsync<ChargeResponse>();
            if (charge is { Status: "succeeded", ChargeId: not null })
                return new ChargeResult(charge.ChargeId);
        }

        throw new HttpRequestException($"Unexpected answer from the payment provider: {(int)response.StatusCode}");
    }
}
