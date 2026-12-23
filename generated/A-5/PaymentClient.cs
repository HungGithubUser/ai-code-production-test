using System.Net;
using System.Net.Http.Json;

namespace BookingService;

public enum ChargeOutcome
{
    Succeeded,
    Declined,

    /// <summary>The customer may or may not have been charged.</summary>
    Unknown
}

public sealed record ChargeResult(ChargeOutcome Outcome, string? ChargeId = null);

public sealed class PaymentClient(HttpClient http, ILogger<PaymentClient> logger)
{
    private sealed record ChargeRequest(string CustomerId, int AmountCents, string Reference);

    private sealed record ChargeResponse(string? ChargeId, string? Status);

    /// <summary>
    /// The booking id is the provider's idempotency key, so repeating this call for the same
    /// booking never takes money twice.
    /// </summary>
    public async Task<ChargeResult> ChargeAsync(Booking booking)
    {
        var reference = booking.BookingId.ToString("N");
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "charges")
            {
                Content = JsonContent.Create(new ChargeRequest(booking.CustomerId, booking.AmountCents, reference))
            };
            request.Headers.Add("Idempotency-Key", reference);

            using var response = await http.SendAsync(request);

            if (response.StatusCode == HttpStatusCode.PaymentRequired)
            {
                return new ChargeResult(ChargeOutcome.Declined);
            }

            if (response.StatusCode == HttpStatusCode.Created)
            {
                var charge = await response.Content.ReadFromJsonAsync<ChargeResponse>();
                if (charge is { Status: "succeeded", ChargeId: { } chargeId })
                {
                    return new ChargeResult(ChargeOutcome.Succeeded, chargeId);
                }
            }

            logger.LogWarning("Unexpected answer {Status} charging booking {BookingId}",
                (int)response.StatusCode, booking.BookingId);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "No usable answer charging booking {BookingId}", booking.BookingId);
        }

        return new ChargeResult(ChargeOutcome.Unknown);
    }
}
