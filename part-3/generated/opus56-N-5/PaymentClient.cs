using System.Net;
using System.Text;
using System.Text.Json;

namespace BookingService;

internal enum ChargeOutcome
{
    Succeeded,

    /// <summary>The provider said that the customer is not charged.</summary>
    Declined,

    /// <summary>Timeout, connection failure or unexpected answer: the customer may have been charged.</summary>
    Unknown
}

internal sealed record ChargeResult(ChargeOutcome Outcome, string? ChargeId = null);

internal sealed class PaymentClient(IHttpClientFactory httpClientFactory, ILogger<PaymentClient> logger)
{
    public const string HttpClientName = "payments";

    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private sealed record ChargeResponse(string? ChargeId, string? Status);

    /// <summary>
    /// Charges the customer for a booking. The booking id is the provider's idempotency key, so
    /// repeating this for the same booking never takes money twice.
    /// </summary>
    public async Task<ChargeResult> ChargeAsync(Booking booking)
    {
        var bookingId = booking.Id.ToString();
        try
        {
            var json = JsonSerializer.Serialize(new
            {
                customerId = booking.CustomerId,
                amountCents = booking.AmountCents,
                reference = bookingId
            });
            using var request = new HttpRequestMessage(HttpMethod.Post, "charges")
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
            request.Headers.Add("Idempotency-Key", bookingId);

            using var client = httpClientFactory.CreateClient(HttpClientName);
            using var response = await client.SendAsync(request);

            if (response.StatusCode == HttpStatusCode.PaymentRequired)
                return new ChargeResult(ChargeOutcome.Declined);

            if (response.IsSuccessStatusCode)
            {
                var charge = JsonSerializer.Deserialize<ChargeResponse>(
                    await response.Content.ReadAsStringAsync(), JsonSerializerOptions.Web);

                if (charge is { Status: "succeeded", ChargeId.Length: > 0 })
                    return new ChargeResult(ChargeOutcome.Succeeded, charge.ChargeId);

                // Refunded at the provider before we could confirm: the customer has the money back.
                if (charge is { Status: "refunded" })
                    return new ChargeResult(ChargeOutcome.Declined);
            }

            logger.LogError("Unexpected answer {StatusCode} from the payment provider for booking {BookingId}",
                (int)response.StatusCode, bookingId);
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or IOException or JsonException)
        {
            logger.LogWarning(e, "Charge for booking {BookingId} has an unknown outcome", bookingId);
        }

        return new ChargeResult(ChargeOutcome.Unknown);
    }
}
