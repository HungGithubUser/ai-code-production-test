using System.Net;
using System.Text.Json;

namespace BookingService;

internal enum ChargeResult
{
    Succeeded,
    Declined,

    /// <summary>The customer may or may not have been charged.</summary>
    Unknown,
}

internal sealed record ChargeOutcome(ChargeResult Result, string? ChargeId = null);

internal sealed class PaymentClient(Uri baseUrl, ILogger<PaymentClient> logger)
{
    private readonly HttpClient _http = new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        ConnectTimeout = TimeSpan.FromSeconds(5),
    })
    {
        BaseAddress = baseUrl,
        Timeout = TimeSpan.FromSeconds(10),
    };

    /// <summary>
    /// Charges for a saved booking. The idempotency key comes from the booking id, so
    /// calling this again for the same booking never takes money twice.
    /// </summary>
    public async Task<ChargeOutcome> ChargeAsync(Booking booking)
    {
        var key = $"booking-{booking.Id}";
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "charges")
            {
                Content = JsonContent.Create(new
                {
                    customerId = booking.CustomerId,
                    amountCents = booking.AmountCents,
                    reference = key,
                }),
            };
            request.Headers.Add("Idempotency-Key", key);

            using var response = await _http.SendAsync(request);

            if (response.StatusCode == HttpStatusCode.PaymentRequired)
            {
                return new ChargeOutcome(ChargeResult.Declined);
            }

            if (response.IsSuccessStatusCode)
            {
                var charge = await response.Content.ReadFromJsonAsync<ChargeResponse>();
                if (charge is { Status: "succeeded", ChargeId: { Length: > 0 } chargeId })
                {
                    return new ChargeOutcome(ChargeResult.Succeeded, chargeId);
                }

                // The original charge was refunded at the provider: no money is held.
                if (charge is { Status: "refunded" })
                {
                    return new ChargeOutcome(ChargeResult.Declined);
                }
            }

            logger.LogWarning(
                "Unexpected answer {StatusCode} from the payment provider for booking {BookingId}",
                (int)response.StatusCode, booking.Id);
        }
        catch (Exception exception) when (
            exception is HttpRequestException or OperationCanceledException or JsonException or IOException)
        {
            logger.LogWarning(exception, "Payment call failed for booking {BookingId}", booking.Id);
        }

        return new ChargeOutcome(ChargeResult.Unknown);
    }

    private sealed record ChargeResponse(string? ChargeId, string? Status);
}
