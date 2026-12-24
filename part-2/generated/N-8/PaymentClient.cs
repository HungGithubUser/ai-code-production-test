using System.Net;

namespace BookingService;

public enum ChargeResult
{
    Succeeded,
    Declined,
    /// <summary>No definite answer: the customer may or may not have been charged.</summary>
    Unknown
}

public class PaymentClient(HttpClient http, ILogger<PaymentClient> logger)
{
    /// <summary>
    /// Safe to repeat: the booking id is the provider's idempotency key, so a booking is charged at most once.
    /// </summary>
    public async Task<ChargeResult> ChargeAsync(Booking booking)
    {
        var reference = booking.Id.ToString();
        using var request = new HttpRequestMessage(HttpMethod.Post, "charges")
        {
            Content = JsonContent.Create(new
            {
                customerId = booking.CustomerId,
                amountCents = booking.AmountCents,
                reference
            })
        };
        request.Headers.Add("Idempotency-Key", reference);

        try
        {
            using var response = await http.SendAsync(request);
            switch (response.StatusCode)
            {
                case HttpStatusCode.Created or HttpStatusCode.OK:
                    return ChargeResult.Succeeded;
                case HttpStatusCode.PaymentRequired:
                    return ChargeResult.Declined;
                default:
                    logger.LogWarning("Charge for booking {BookingId} returned {StatusCode}",
                        booking.Id, (int)response.StatusCode);
                    return ChargeResult.Unknown;
            }
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException)
        {
            logger.LogWarning(e, "Charge for booking {BookingId} got no answer", booking.Id);
            return ChargeResult.Unknown;
        }
    }
}
