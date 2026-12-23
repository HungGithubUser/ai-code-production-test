using System.Net;

namespace BookingService;

public enum PaymentOutcome
{
    Succeeded,
    Declined,
    /// <summary>The customer may or may not have been charged.</summary>
    Unknown,
}

public record PaymentResult(PaymentOutcome Outcome, string? ChargeId = null);

public class PaymentClient(IHttpClientFactory clients, ILogger<PaymentClient> logger)
{
    public const string Name = "payments";

    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Safe to repeat: the booking id is the provider's idempotency key, so however often this is
    /// called for one booking, the customer is charged at most once.
    /// </summary>
    public async Task<PaymentResult> ChargeAsync(Booking booking)
    {
        var reference = booking.Id.ToString();
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "charges")
            {
                Content = JsonContent.Create(new
                {
                    customerId = booking.CustomerId,
                    amountCents = booking.AmountCents,
                    reference,
                }),
            };
            request.Headers.Add("Idempotency-Key", reference);

            using var client = clients.CreateClient(Name);
            using var response = await client.SendAsync(request);

            if (response.StatusCode == HttpStatusCode.PaymentRequired)
                return new PaymentResult(PaymentOutcome.Declined);

            if (response.IsSuccessStatusCode)
            {
                var charge = await response.Content.ReadFromJsonAsync<Charge>();
                if (charge is { Status: "succeeded", ChargeId: not null })
                    return new PaymentResult(PaymentOutcome.Succeeded, charge.ChargeId);
            }

            logger.LogWarning("Unexpected answer {StatusCode} from the payment provider for booking {BookingId}",
                (int)response.StatusCode, booking.Id);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "No usable answer from the payment provider for booking {BookingId}",
                booking.Id);
        }

        return new PaymentResult(PaymentOutcome.Unknown);
    }

    private record Charge(string? ChargeId, string? Status);
}
