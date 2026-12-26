using System.Net;
using System.Text;
using System.Text.Json;

namespace BookingService;

public enum ChargeOutcome
{
    Succeeded,
    Declined,

    /// <summary>Timeout, connection failure or unexpected answer: the customer may or may not be charged.</summary>
    Unknown
}

public record ChargeResult(ChargeOutcome Outcome, string? ChargeId = null);

public class PaymentClient(HttpClient http, ILogger<PaymentClient> logger)
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Charges the customer for a booking. The booking id is the provider's idempotency key, so
    /// repeating the call for the same booking never takes money twice.
    /// </summary>
    public async Task<ChargeResult> ChargeAsync(Booking booking)
    {
        var bookingId = booking.Id.ToString();
        var body = JsonSerializer.Serialize(new
        {
            customerId = booking.CustomerId,
            amountCents = booking.AmountCents,
            reference = bookingId
        });

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "charges");
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
            request.Headers.Add("Idempotency-Key", bookingId);

            using var response = await http.SendAsync(request);
            if (response.StatusCode == HttpStatusCode.PaymentRequired)
                return new ChargeResult(ChargeOutcome.Declined);

            if (response.IsSuccessStatusCode)
            {
                var charge = await response.Content.ReadFromJsonAsync<ChargeResponse>();
                if (charge is { ChargeId: { Length: > 0 } chargeId, Status: "succeeded" })
                    return new ChargeResult(ChargeOutcome.Succeeded, chargeId);
            }

            logger.LogWarning("Unexpected answer {StatusCode} from the payment provider for booking {BookingId}",
                (int)response.StatusCode, bookingId);
        }
        catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException
            or JsonException or IOException or NotSupportedException or InvalidOperationException)
        {
            logger.LogWarning(exception, "No usable answer from the payment provider for booking {BookingId}", bookingId);
        }

        return new ChargeResult(ChargeOutcome.Unknown);
    }

    private record ChargeResponse(string? ChargeId, string? Status);
}
