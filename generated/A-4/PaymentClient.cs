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

public sealed class PaymentClient(IHttpClientFactory httpClientFactory, ILogger<PaymentClient> logger)
{
    public const string HttpClientName = "payments";

    /// <summary>
    /// Charges for a booking. The booking id is the provider's idempotency key, so this is safe to repeat.
    /// </summary>
    public async Task<ChargeResult> ChargeAsync(Booking booking)
    {
        try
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

            // Deliberately not tied to the caller's request: a client that hangs up must not abort a charge.
            using var client = httpClientFactory.CreateClient(HttpClientName);
            using var response = await client.SendAsync(request);

            if (response.StatusCode == HttpStatusCode.PaymentRequired)
                return new ChargeResult(ChargeOutcome.Declined);

            if (response.StatusCode == HttpStatusCode.Created)
            {
                var charge = await response.Content.ReadFromJsonAsync<Charge>();
                if (charge is { ChargeId: not null, Status: "succeeded" })
                    return new ChargeResult(ChargeOutcome.Succeeded, charge.ChargeId);
            }

            logger.LogWarning("Unexpected answer {Status} from payment provider for booking {BookingId}",
                (int)response.StatusCode, booking.Id);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Payment request failed for booking {BookingId}", booking.Id);
        }

        return new ChargeResult(ChargeOutcome.Unknown);
    }

    private sealed record Charge(string? ChargeId, string? Status);
}
