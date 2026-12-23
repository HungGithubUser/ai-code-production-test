using System.Net;

namespace BookingService;

public enum ChargeResult { Succeeded, Declined, Unknown }

public record ChargeOutcome(ChargeResult Result, string? ChargeId = null);

public class PaymentClient(IHttpClientFactory clients, ILogger<PaymentClient> logger)
{
    public const string ClientName = "payments";

    // Attempts * timeout must stay below the booking lease in BookingStore.
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private const int Attempts = 2;

    /// <summary>
    /// Charges for a booking. The booking id is the provider's idempotency key,
    /// so this can be repeated any number of times and takes money at most once.
    /// </summary>
    public async Task<ChargeOutcome> ChargeAsync(Booking booking)
    {
        for (var attempt = 1; attempt <= Attempts; attempt++)
        {
            try
            {
                using var content = JsonContent.Create(new
                {
                    customerId = booking.CustomerId,
                    amountCents = booking.AmountCents,
                    reference = booking.Id
                });
                await content.LoadIntoBufferAsync(); // send a Content-Length instead of chunks

                using var request = new HttpRequestMessage(HttpMethod.Post, "charges") { Content = content };
                request.Headers.Add("Idempotency-Key", booking.Id);

                using var response = await clients.CreateClient(ClientName).SendAsync(request);

                if (response.StatusCode == HttpStatusCode.PaymentRequired)
                    return new ChargeOutcome(ChargeResult.Declined);

                if (response.IsSuccessStatusCode)
                {
                    var charge = await response.Content.ReadFromJsonAsync<Charge>();
                    if (charge is { Status: "succeeded" })
                        return new ChargeOutcome(ChargeResult.Succeeded, charge.ChargeId);
                }

                logger.LogWarning("Charge for booking {BookingId} got unexpected status {Status}",
                    booking.Id, (int)response.StatusCode);
            }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "Charge for booking {BookingId} failed", booking.Id);
            }

            if (attempt < Attempts)
                await Task.Delay(200);
        }

        return new ChargeOutcome(ChargeResult.Unknown);
    }

    private record Charge(string ChargeId, string Status);
}
