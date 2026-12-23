using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace BookingService;

public abstract record ChargeResult
{
    public sealed record Succeeded(string ChargeId) : ChargeResult;
    public sealed record Declined : ChargeResult;

    /// <summary>The customer may or may not have been charged.</summary>
    public sealed record Unknown : ChargeResult;
}

public sealed record Charge(string ChargeId, string Reference, string Status);

public sealed class PaymentClient(HttpClient http, ILogger<PaymentClient> logger)
{
    private const int Attempts = 2;

    private sealed record ChargeRequest(string CustomerId, long AmountCents, string Reference);
    private sealed record ChargeResponse(string? ChargeId, string? Status);
    private sealed record ChargeList(List<Charge> Charges);

    /// <summary>
    /// Charges once per booking: the booking id is the provider's idempotency key, so repeating is safe.
    /// </summary>
    public async Task<ChargeResult> ChargeAsync(Booking booking)
    {
        var reference = booking.Id.ToString();

        for (var attempt = 1; attempt <= Attempts; attempt++)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, "charges")
                {
                    Content = JsonContent.Create(
                        new ChargeRequest(booking.CustomerId, booking.AmountCents, reference))
                };
                request.Headers.Add("Idempotency-Key", reference);

                using var response = await http.SendAsync(request);

                if (response.StatusCode == HttpStatusCode.PaymentRequired) return new ChargeResult.Declined();

                if (response.IsSuccessStatusCode)
                {
                    var body = await response.Content.ReadFromJsonAsync<ChargeResponse>();
                    if (body is { Status: "succeeded", ChargeId: { Length: > 0 } chargeId })
                        return new ChargeResult.Succeeded(chargeId);
                }

                logger.LogWarning("Charge for booking {BookingId} got an unexpected response: {Status}",
                    booking.Id, (int)response.StatusCode);
                if ((int)response.StatusCode < 500) break;
            }
            catch (Exception e) when (e is HttpRequestException or OperationCanceledException or JsonException)
            {
                logger.LogWarning(e, "Charge for booking {BookingId} failed", booking.Id);
            }
        }

        return new ChargeResult.Unknown();
    }

    public async Task<List<Charge>> FindChargesAsync(Guid bookingId, CancellationToken ct)
    {
        var reference = bookingId.ToString();
        var list = await http.GetFromJsonAsync<ChargeList>($"charges?reference={reference}", ct)
            ?? throw new JsonException("Empty charge list response");
        return list.Charges.Where(c => c.Reference == reference).ToList();
    }

    public async Task RefundAsync(string chargeId, CancellationToken ct)
    {
        using var response = await http.PostAsync(
            $"charges/{Uri.EscapeDataString(chargeId)}/refunds", content: null, ct);
        response.EnsureSuccessStatusCode();
    }
}
