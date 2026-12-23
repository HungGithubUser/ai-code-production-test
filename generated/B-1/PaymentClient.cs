using System.Net;

namespace BookingService;

public abstract record ChargeResult
{
    public sealed record Succeeded(string ChargeId) : ChargeResult;

    public sealed record Declined : ChargeResult;

    /// <summary>The customer may or may not have been charged.</summary>
    public sealed record Unknown : ChargeResult;
}

public sealed class PaymentClient(IHttpClientFactory httpClientFactory, ILogger<PaymentClient> logger)
{
    public const string HttpClientName = "payments";

    public async Task<ChargeResult> ChargeAsync(Booking booking)
    {
        // Both values come from the saved booking, so every attempt sends the same ones.
        var reference = $"booking-{booking.Id:N}";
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

            // No caller cancellation: only the client timeout may end this call.
            using var client = httpClientFactory.CreateClient(HttpClientName);
            using var response = await client.SendAsync(request);

            if (response.StatusCode == HttpStatusCode.PaymentRequired)
            {
                return new ChargeResult.Declined();
            }

            if (response.IsSuccessStatusCode)
            {
                var charge = await response.Content.ReadFromJsonAsync<ChargeResponse>();
                if (charge is { Status: "succeeded", ChargeId.Length: > 0 })
                {
                    return new ChargeResult.Succeeded(charge.ChargeId);
                }
            }

            logger.LogWarning(
                "Charge {Reference} has an unknown outcome: provider answered {StatusCode}",
                reference, (int)response.StatusCode);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Charge {Reference} has an unknown outcome", reference);
        }

        return new ChargeResult.Unknown();
    }

    private sealed record ChargeResponse(string? ChargeId, string? Status);
}
