using System.Net;
using System.Net.Http.Json;

namespace BookingService;

public abstract record ChargeResult
{
    public sealed record Succeeded(string ChargeId) : ChargeResult;
    public sealed record Declined : ChargeResult;

    /// <summary>Timeout, error or unexpected answer: the customer may or may not have been charged.</summary>
    public sealed record Unknown : ChargeResult;
}

public sealed record Charge(string ChargeId, string CustomerId, long AmountCents, string Reference, string Status);

public sealed class PaymentClient(IHttpClientFactory factory, ILogger<PaymentClient> logger)
{
    public const string Name = "payments";

    private sealed record ChargeResponse(string? ChargeId, string? Status);
    private sealed record ChargeList(List<Charge>? Charges);

    // None of these take the caller's cancellation token: once started, a call runs to its own timeout.

    public async Task<ChargeResult> ChargeAsync(Booking booking)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "charges")
            {
                Content = JsonContent.Create(new
                {
                    customerId = booking.CustomerId,
                    amountCents = booking.AmountCents,
                    reference = booking.PaymentReference
                })
            };
            request.Headers.Add("Idempotency-Key", booking.PaymentReference);

            using var response = await factory.CreateClient(Name).SendAsync(request);
            if (response.StatusCode == HttpStatusCode.PaymentRequired)
            {
                return new ChargeResult.Declined();
            }
            if (response.StatusCode == HttpStatusCode.Created)
            {
                var body = await response.Content.ReadFromJsonAsync<ChargeResponse>();
                if (body is { Status: "succeeded", ChargeId: { Length: > 0 } chargeId })
                {
                    return new ChargeResult.Succeeded(chargeId);
                }
            }
            logger.LogWarning("Unexpected answer {Status} charging booking {BookingId}", (int)response.StatusCode, booking.Id);
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "No answer charging booking {BookingId}", booking.Id);
        }
        return new ChargeResult.Unknown();
    }

    /// <summary>Throws when the provider cannot be asked; an empty list means it has no such charge.</summary>
    public async Task<IReadOnlyList<Charge>> FindAsync(string reference)
    {
        var list = await factory.CreateClient(Name)
            .GetFromJsonAsync<ChargeList>($"charges?reference={Uri.EscapeDataString(reference)}");
        var charges = list?.Charges ?? throw new InvalidOperationException("Provider returned no charge list");
        return charges.Where(c => c.Reference == reference).ToList();
    }

    public async Task RefundAsync(string chargeId)
    {
        using var response = await factory.CreateClient(Name)
            .PostAsync($"charges/{Uri.EscapeDataString(chargeId)}/refunds", content: null);
        response.EnsureSuccessStatusCode();
    }
}
