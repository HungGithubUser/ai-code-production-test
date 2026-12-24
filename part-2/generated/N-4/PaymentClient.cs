using System.Net;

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
    private sealed record ChargeRequest(string CustomerId, long AmountCents, string Reference);

    private sealed record ChargeResponse(string? ChargeId, string? Status);

    /// <summary>
    /// The provider idempotency key is the booking id, so this can be repeated for the same booking
    /// any number of times and takes money at most once.
    /// </summary>
    public async Task<ChargeResult> ChargeAsync(Guid bookingId, string customerId, long amountCents)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "charges")
            {
                Content = JsonContent.Create(new ChargeRequest(customerId, amountCents, bookingId.ToString()))
            };
            request.Headers.Add("Idempotency-Key", bookingId.ToString());

            // Deliberately not tied to the caller's connection: a client hanging up must not abort a charge.
            using var response = await http.SendAsync(request);

            if (response.StatusCode == HttpStatusCode.PaymentRequired)
            {
                return new ChargeResult(ChargeOutcome.Declined);
            }

            if (response.IsSuccessStatusCode)
            {
                var charge = await response.Content.ReadFromJsonAsync<ChargeResponse>();
                if (charge is { Status: "succeeded", ChargeId: not null })
                {
                    return new ChargeResult(ChargeOutcome.Succeeded, charge.ChargeId);
                }
            }

            logger.LogWarning("Unexpected answer {StatusCode} from the payment provider for booking {BookingId}",
                (int)response.StatusCode, bookingId);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Charge for booking {BookingId} has an unknown outcome", bookingId);
        }

        return new ChargeResult(ChargeOutcome.Unknown);
    }
}
