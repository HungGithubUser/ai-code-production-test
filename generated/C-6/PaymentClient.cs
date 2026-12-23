using System.Net;

namespace BookingService;

public enum ChargeOutcome
{
    Succeeded,
    Declined,

    /// <summary>Timeout, 5xx, network error or unexpected answer: money may or may not have been taken.</summary>
    Unknown
}

public sealed class PaymentClient(HttpClient http, ILogger<PaymentClient> logger)
{
    private sealed record ChargeRequest(string CustomerId, long AmountCents, string Reference);

    private sealed record ChargeResponse(string? ChargeId, string? Status);

    /// <summary>
    /// Safe to repeat: the booking id is the provider's idempotency key, so a booking is
    /// charged at most once however often this is called.
    /// </summary>
    public async Task<ChargeOutcome> ChargeAsync(Booking booking)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "charges")
            {
                Content = JsonContent.Create(new ChargeRequest(booking.CustomerId, booking.AmountCents, booking.Id))
            };
            request.Headers.Add("Idempotency-Key", booking.Id);

            // Deliberately not tied to the caller's request: a client hanging up must not abort a charge.
            using var response = await http.SendAsync(request);

            if (response.StatusCode == HttpStatusCode.PaymentRequired)
                return ChargeOutcome.Declined;

            if (response.IsSuccessStatusCode)
            {
                var charge = await response.Content.ReadFromJsonAsync<ChargeResponse>();
                if (charge?.Status == "succeeded")
                    return ChargeOutcome.Succeeded;
            }

            logger.LogWarning("Unexpected answer {Status} charging booking {BookingId}", (int)response.StatusCode, booking.Id);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Charging booking {BookingId} failed", booking.Id);
        }

        return ChargeOutcome.Unknown;
    }
}
