using System.Net;
using System.Text;
using System.Text.Json;

namespace BookingService;

public enum ChargeOutcome
{
    Succeeded,
    Declined,
    /// <summary>The customer may or may not have been charged.</summary>
    Unknown,
}

public sealed record ChargeResult(ChargeOutcome Outcome, string? ChargeId = null);

public sealed class PaymentClient(HttpClient http, ILogger<PaymentClient> logger)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private sealed record ChargeResponse(string? ChargeId, string? Status);

    /// <summary>
    /// Safe to repeat: the booking id is the provider's idempotency key, so one booking is charged at most once.
    /// </summary>
    public async Task<ChargeResult> ChargeAsync(Booking booking)
    {
        var bookingId = booking.Id.ToString();
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "charges")
            {
                Content = new StringContent(
                    JsonSerializer.Serialize(
                        new { customerId = booking.CustomerId, amountCents = booking.AmountCents, reference = bookingId },
                        Json),
                    Encoding.UTF8,
                    "application/json"),
            };
            request.Headers.Add("Idempotency-Key", bookingId);

            using var response = await http.SendAsync(request);
            if (response.StatusCode == HttpStatusCode.PaymentRequired)
            {
                return new ChargeResult(ChargeOutcome.Declined);
            }

            if (response.IsSuccessStatusCode)
            {
                var charge = JsonSerializer.Deserialize<ChargeResponse>(await response.Content.ReadAsStringAsync(), Json);
                if (charge is { Status: "succeeded", ChargeId: not null })
                {
                    return new ChargeResult(ChargeOutcome.Succeeded, charge.ChargeId);
                }
            }

            logger.LogWarning("Unexpected payment response {Status} for booking {BookingId}",
                (int)response.StatusCode, bookingId);
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or JsonException or IOException)
        {
            logger.LogWarning(e, "Payment call failed for booking {BookingId}", bookingId);
        }

        return new ChargeResult(ChargeOutcome.Unknown);
    }
}
