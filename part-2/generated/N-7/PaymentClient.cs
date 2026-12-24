using System.Net;

namespace BookingService;

/// <summary>A definitive answer from the provider.</summary>
public record ChargeResult(bool Succeeded, string? ChargeId);

public class PaymentClient(IHttpClientFactory httpClientFactory)
{
    public const string HttpClientName = "payments";

    /// <summary>
    /// Charges for a booking. The booking id is the provider's idempotency key, so this is safe
    /// to repeat. Throws when the outcome is unknown (timeout, 5xx, unexpected answer).
    /// </summary>
    public async Task<ChargeResult> ChargeAsync(Booking booking)
    {
        var client = httpClientFactory.CreateClient(HttpClientName);
        using var request = new HttpRequestMessage(HttpMethod.Post, "charges")
        {
            Content = JsonContent.Create(new
            {
                customerId = booking.CustomerId,
                amountCents = booking.AmountCents,
                reference = booking.Id.ToString(),
            }),
        };
        request.Headers.Add("Idempotency-Key", booking.Id.ToString());

        using var response = await client.SendAsync(request);

        if (response.StatusCode == HttpStatusCode.PaymentRequired)
        {
            return new ChargeResult(false, null);
        }

        response.EnsureSuccessStatusCode();
        var charge = await response.Content.ReadFromJsonAsync<ChargeResponse>();

        return charge?.Status switch
        {
            "succeeded" => new ChargeResult(true, charge.ChargeId),
            "refunded" => new ChargeResult(false, charge.ChargeId),
            _ => throw new HttpRequestException($"Unexpected charge status '{charge?.Status}'."),
        };
    }

    private record ChargeResponse(string? ChargeId, string? Status);
}
