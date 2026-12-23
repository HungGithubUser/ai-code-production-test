using System.Net;
using System.Net.Http.Json;

namespace BookingService;

public abstract record ChargeResult
{
    public sealed record Succeeded(string ChargeId) : ChargeResult;
    public sealed record Declined : ChargeResult;

    /// <summary>The customer may or may not have been charged.</summary>
    public sealed record Unknown : ChargeResult;
}

public sealed record Charge(string ChargeId, string CustomerId, long AmountCents, string Reference, string Status);

public sealed class PaymentClient(HttpClient http, ILogger<PaymentClient> logger)
{
    private sealed record ChargeRequest(string CustomerId, long AmountCents, string Reference);
    private sealed record ChargeResponse(string? ChargeId, string? Status);
    private sealed record ChargeList(List<Charge>? Charges);

    /// <summary>
    /// Deliberately takes no cancellation token: once sent, the outcome must be read and saved.
    /// The HttpClient timeout bounds the call.
    /// </summary>
    public async Task<ChargeResult> ChargeAsync(Booking booking)
    {
        try
        {
            using var content = JsonContent.Create(
                new ChargeRequest(booking.CustomerId, booking.AmountCents, booking.PaymentReference));
            await content.LoadIntoBufferAsync(); // send Content-Length instead of chunked

            using var request = new HttpRequestMessage(HttpMethod.Post, "charges") { Content = content };
            request.Headers.Add("Idempotency-Key", booking.PaymentReference);

            using var response = await http.SendAsync(request);

            if (response.StatusCode == HttpStatusCode.PaymentRequired)
            {
                return new ChargeResult.Declined();
            }

            if (response.StatusCode == HttpStatusCode.Created)
            {
                var body = await response.Content.ReadFromJsonAsync<ChargeResponse>();
                if (body is { Status: "succeeded", ChargeId.Length: > 0 })
                {
                    return new ChargeResult.Succeeded(body.ChargeId);
                }
            }

            logger.LogWarning("Unexpected answer {Status} charging booking {BookingId}",
                (int)response.StatusCode, booking.Id);
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "Charge outcome unknown for booking {BookingId}", booking.Id);
        }

        return new ChargeResult.Unknown();
    }

    /// <summary>Throws when the provider cannot give a reliable answer.</summary>
    public async Task<IReadOnlyList<Charge>> FindChargesAsync(string reference)
    {
        using var response = await http.GetAsync($"charges?reference={Uri.EscapeDataString(reference)}");
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadFromJsonAsync<ChargeList>();
        var charges = body?.Charges ?? throw new InvalidOperationException("Charge list missing in provider response.");
        return charges.Where(c => c.Reference == reference).ToList();
    }

    public async Task RefundAsync(string chargeId)
    {
        using var response = await http.PostAsync($"charges/{Uri.EscapeDataString(chargeId)}/refunds", null);
        response.EnsureSuccessStatusCode();
    }
}
