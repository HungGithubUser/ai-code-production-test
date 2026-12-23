using System.Net;
using System.Text.Json;

namespace BookingService;

public enum ChargeResult { Succeeded, Declined, Unknown }

public sealed record ChargeOutcome(ChargeResult Result, string? ChargeId = null);

public sealed class PaymentClient(IHttpClientFactory httpFactory, ILogger<PaymentClient> logger)
{
    public const string Name = "payments";
    public static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(10);

    private static readonly TimeSpan[] RetryDelays =
        [TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(600)];

    /// <summary>
    /// Charges a booking. The booking id is the provider's idempotency key, so this is safe to
    /// repeat at any time: the customer is charged at most once per booking.
    /// Deliberately not tied to the client's connection: a charge that has started is followed through.
    /// </summary>
    public async Task<ChargeOutcome> ChargeAsync(Booking booking)
    {
        for (var attempt = 0; ; attempt++)
        {
            var outcome = await TryChargeAsync(booking);
            if (outcome.Result != ChargeResult.Unknown || attempt == RetryDelays.Length)
            {
                return outcome;
            }

            await Task.Delay(RetryDelays[attempt]);
        }
    }

    private async Task<ChargeOutcome> TryChargeAsync(Booking booking)
    {
        try
        {
            var http = httpFactory.CreateClient(Name);
            using var request = new HttpRequestMessage(HttpMethod.Post, "charges")
            {
                Content = JsonContent.Create(new
                {
                    customerId = booking.CustomerId,
                    amountCents = booking.AmountCents,
                    reference = booking.Id.ToString()
                })
            };
            request.Headers.Add("Idempotency-Key", booking.Id.ToString());
            // Send a Content-Length instead of a chunked body.
            await request.Content.LoadIntoBufferAsync();

            using var response = await http.SendAsync(request);

            if (response.StatusCode == HttpStatusCode.PaymentRequired)
            {
                return new ChargeOutcome(ChargeResult.Declined);
            }

            if (response.StatusCode == HttpStatusCode.Created)
            {
                var charge = await response.Content.ReadFromJsonAsync<ChargeResponse>();
                if (charge is { ChargeId: not null, Status: "succeeded" })
                {
                    return new ChargeOutcome(ChargeResult.Succeeded, charge.ChargeId);
                }
            }

            logger.LogWarning("Unexpected answer {StatusCode} charging booking {BookingId}",
                (int)response.StatusCode, booking.Id);
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException
                                      or JsonException or IOException)
        {
            logger.LogWarning(e, "No usable answer charging booking {BookingId}", booking.Id);
        }

        return new ChargeOutcome(ChargeResult.Unknown);
    }

    private sealed record ChargeResponse(string? ChargeId, string? Status);
}
