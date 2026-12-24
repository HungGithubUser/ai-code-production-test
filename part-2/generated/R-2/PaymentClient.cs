using System.Net;
using System.Net.Http.Json;

namespace BookingService;

public enum ChargeOutcome
{
    Succeeded,
    Declined,
    /// <summary>The provider, or something in front of it, answered 5xx.</summary>
    ServerError,
    /// <summary>Any other answer, for example "key in use". Try again later with the same key.</summary>
    Unknown
}

public sealed record Charge(string ChargeId, string CustomerId, long AmountCents, string Reference, string Status);

public sealed class PaymentClient(IHttpClientFactory clients, ILogger<PaymentClient> logger)
{
    public const string HttpClientName = "payments";

    private sealed record ChargeList(List<Charge> Charges);

    public async Task<ChargeOutcome> ChargeAsync(Booking booking, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "charges")
        {
            // The body must be identical every time the same key is sent.
            Content = JsonContent.Create(new
            {
                customerId = booking.CustomerId,
                amountCents = booking.AmountCents,
                reference = booking.Id.ToString()
            })
        };
        request.Headers.Add("Idempotency-Key", $"booking-{booking.Id}-{booking.PaymentAttempt}");

        using var response = await clients.CreateClient(HttpClientName).SendAsync(request, cancellationToken);
        switch (response.StatusCode)
        {
            case HttpStatusCode.Created:
                return ChargeOutcome.Succeeded;
            case HttpStatusCode.PaymentRequired:
                return ChargeOutcome.Declined;
            default:
                logger.LogWarning("Charge for booking {BookingId} answered {Status}",
                    booking.Id, (int)response.StatusCode);
                return (int)response.StatusCode >= 500 ? ChargeOutcome.ServerError : ChargeOutcome.Unknown;
        }
    }

    /// <summary>Charges that took money and have not been refunded, in a stable order.</summary>
    public async Task<List<Charge>> FindSucceededChargesAsync(Guid bookingId, CancellationToken cancellationToken)
    {
        var reference = bookingId.ToString();
        var list = await clients.CreateClient(HttpClientName)
            .GetFromJsonAsync<ChargeList>($"charges?reference={Uri.EscapeDataString(reference)}", cancellationToken)
            ?? throw new HttpRequestException("Empty charge list from the payment provider.");

        return list.Charges
            .Where(c => c.Reference == reference && c.Status == "succeeded")
            .OrderBy(c => c.ChargeId, StringComparer.Ordinal)
            .ToList();
    }

    public async Task RefundAsync(string chargeId, CancellationToken cancellationToken)
    {
        using var response = await clients.CreateClient(HttpClientName)
            .PostAsync($"charges/{Uri.EscapeDataString(chargeId)}/refunds", null, cancellationToken);
        response.EnsureSuccessStatusCode();
    }
}
