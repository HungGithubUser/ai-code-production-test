using System.Net;
using System.Net.Http.Json;

namespace BookingService;

public enum PaymentOutcome
{
    Succeeded,
    Declined,
    /// <summary>The customer may or may not have been charged.</summary>
    Unknown,
}

public record PaymentResult(PaymentOutcome Outcome, string? ChargeId = null);

public class PaymentClient(HttpClient http, ILogger<PaymentClient> logger)
{
    /// <summary>
    /// Safe to repeat: the booking id is the provider's idempotency key, so every attempt
    /// for one booking refers to the same charge.
    /// </summary>
    public async Task<PaymentResult> ChargeAsync(Booking booking)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "charges")
            {
                Content = JsonContent.Create(new ChargeRequest(booking.CustomerId, booking.PriceCents, booking.Id)),
            };
            request.Headers.Add("Idempotency-Key", booking.Id);

            using var response = await http.SendAsync(request);

            if (response.StatusCode == HttpStatusCode.PaymentRequired)
            {
                return new PaymentResult(PaymentOutcome.Declined);
            }

            if (response.StatusCode == HttpStatusCode.Created)
            {
                var charge = await response.Content.ReadFromJsonAsync<ChargeResponse>();
                if (charge is { Status: "succeeded" })
                {
                    return new PaymentResult(PaymentOutcome.Succeeded, charge.ChargeId);
                }
            }

            logger.LogWarning("Unexpected payment response {StatusCode} for booking {BookingId}",
                (int)response.StatusCode, booking.Id);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Payment request failed for booking {BookingId}", booking.Id);
        }

        return new PaymentResult(PaymentOutcome.Unknown);
    }

    private record ChargeRequest(string CustomerId, long AmountCents, string Reference);

    private record ChargeResponse(string ChargeId, string Status);
}
