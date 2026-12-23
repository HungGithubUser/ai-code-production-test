using System.Net;

namespace BookingService;

public abstract record ChargeResult
{
    public sealed record Succeeded(string ChargeId) : ChargeResult;
    public sealed record Declined : ChargeResult;
    /// <summary>The customer may or may not have been charged.</summary>
    public sealed record Unknown : ChargeResult;
}

public record Charge(string ChargeId, string CustomerId, long AmountCents, string Reference, string Status);

public class PaymentClient(HttpClient http, ILogger<PaymentClient> logger)
{
    private record ChargeResponse(string? ChargeId, string? Status);
    private record ChargeList(List<Charge> Charges);

    // No cancellation tokens from callers: a charge that has started is seen through.
    // HttpClient.Timeout bounds every call.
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

            using var response = await http.SendAsync(request);

            if (response.StatusCode == HttpStatusCode.PaymentRequired)
                return new ChargeResult.Declined();

            if (response.StatusCode == HttpStatusCode.Created)
            {
                var body = await response.Content.ReadFromJsonAsync<ChargeResponse>();
                if (body is { ChargeId: not null, Status: "succeeded" })
                    return new ChargeResult.Succeeded(body.ChargeId);
            }

            logger.LogWarning("Unexpected answer {Status} when charging booking {BookingId}",
                (int)response.StatusCode, booking.Id);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "No usable answer when charging booking {BookingId}", booking.Id);
        }

        return new ChargeResult.Unknown();
    }

    public async Task<IReadOnlyList<Charge>> FindChargesAsync(string reference)
    {
        var list = await http.GetFromJsonAsync<ChargeList>($"charges?reference={Uri.EscapeDataString(reference)}")
            ?? throw new InvalidOperationException("Empty charge list from the payment provider.");
        return list.Charges.Where(c => c.Reference == reference).ToList();
    }

    public async Task RefundAsync(string chargeId)
    {
        using var response = await http.PostAsync($"charges/{Uri.EscapeDataString(chargeId)}/refunds", null);
        response.EnsureSuccessStatusCode();
    }
}
