using System.Net;
using System.Text.Json;

namespace BookingService;

public enum ChargeOutcome { Succeeded, Declined, Refunded, Unknown }

public sealed record ChargeResult(ChargeOutcome Outcome, string? ChargeId = null);

public sealed record Charge(string ChargeId, string CustomerId, int AmountCents, string Reference, string Status);

public sealed class PaymentClient(IHttpClientFactory clients, ILogger<PaymentClient> logger)
{
    public const string HttpClientName = "payments";

    private sealed record ChargeResponse(string? ChargeId, string? Status);

    private sealed record ChargeList(List<Charge>? Charges);

    // Both are derived from the saved booking, so every retry sends the same values.
    private static string Reference(Guid bookingId) => $"booking-{bookingId}";

    public async Task<ChargeResult> ChargeAsync(Booking booking)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "charges")
        {
            Content = JsonContent.Create(new
            {
                customerId = booking.CustomerId,
                amountCents = booking.AmountCents,
                reference = Reference(booking.Id)
            })
        };
        request.Headers.Add("Idempotency-Key", Reference(booking.Id));

        try
        {
            using var client = clients.CreateClient(HttpClientName);
            using var response = await client.SendAsync(request);

            if (response.StatusCode == HttpStatusCode.PaymentRequired)
                return new ChargeResult(ChargeOutcome.Declined);

            if (response.IsSuccessStatusCode)
            {
                var body = await response.Content.ReadFromJsonAsync<ChargeResponse>();
                if (body is { Status: "succeeded", ChargeId: not null })
                    return new ChargeResult(ChargeOutcome.Succeeded, body.ChargeId);
                if (body is { Status: "refunded" })
                    return new ChargeResult(ChargeOutcome.Refunded);
            }

            logger.LogWarning("Charge for booking {BookingId} has unknown outcome: HTTP {Status}",
                booking.Id, (int)response.StatusCode);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException)
        {
            logger.LogWarning(e, "Charge for booking {BookingId} has unknown outcome", booking.Id);
        }

        return new ChargeResult(ChargeOutcome.Unknown);
    }

    /// <summary>Throws when the provider cannot give an answer.</summary>
    public async Task<IReadOnlyList<Charge>> FindChargesAsync(Guid bookingId)
    {
        var reference = Reference(bookingId);
        using var client = clients.CreateClient(HttpClientName);
        var list = await client.GetFromJsonAsync<ChargeList>($"charges?reference={Uri.EscapeDataString(reference)}");
        if (list?.Charges is null) throw new JsonException("Charge list without 'charges'.");
        return list.Charges.Where(c => c.Reference == reference).ToList();
    }

    /// <summary>
    /// Throws when the refund is not known to have happened. The provider takes no idempotency key here,
    /// so callers look up the charge status before every attempt.
    /// </summary>
    public async Task RefundAsync(string chargeId)
    {
        using var client = clients.CreateClient(HttpClientName);
        using var response = await client.PostAsync($"charges/{Uri.EscapeDataString(chargeId)}/refunds", null);
        response.EnsureSuccessStatusCode();
    }
}
