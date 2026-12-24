using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace BookingService;

public enum ChargeOutcome
{
    Succeeded,
    Declined,

    /// <summary>The customer may or may not have been charged.</summary>
    Unknown
}

public sealed record ChargeResult(ChargeOutcome Outcome, string? ChargeId = null);

public sealed class PaymentClient(IHttpClientFactory clients, ILogger<PaymentClient> logger)
{
    public const string HttpClientName = "payments";

    /// <summary>
    /// Charges for a booking. The booking id is the provider's idempotency key, so calling this again
    /// for the same booking, from any instance, never takes money twice.
    /// </summary>
    public async Task<ChargeResult> ChargeAsync(Booking booking)
    {
        var reference = booking.Id.ToString("N");
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "charges")
            {
                Content = JsonContent.Create(new ChargeRequest(booking.CustomerId, booking.AmountCents, reference))
            };
            request.Headers.Add("Idempotency-Key", reference);

            // Deliberately not tied to the incoming request: a client hanging up must not abort a charge.
            using var response = await clients.CreateClient(HttpClientName).SendAsync(request);

            if (response.StatusCode == HttpStatusCode.PaymentRequired)
                return new ChargeResult(ChargeOutcome.Declined);

            if (response.StatusCode == HttpStatusCode.Created)
            {
                var charge = await response.Content.ReadFromJsonAsync<ChargeResponse>();
                if (charge is { Status: "succeeded", ChargeId: not null })
                    return new ChargeResult(ChargeOutcome.Succeeded, charge.ChargeId);
            }

            logger.LogWarning("Unexpected answer {StatusCode} from the payment provider for booking {BookingId}",
                (int)response.StatusCode, booking.Id);
        }
        catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException
                                              or JsonException or IOException)
        {
            logger.LogWarning(exception, "No usable answer from the payment provider for booking {BookingId}", booking.Id);
        }

        return new ChargeResult(ChargeOutcome.Unknown);
    }

    private sealed record ChargeRequest(string CustomerId, long AmountCents, string Reference);

    private sealed record ChargeResponse(string? ChargeId, string? Status);
}
