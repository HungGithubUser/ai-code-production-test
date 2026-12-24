using System.Net;

namespace BookingService;

public enum ChargeOutcome
{
    Succeeded,
    Declined,
    /// <summary>No usable answer: the customer may or may not have been charged.</summary>
    Unknown
}

public sealed record ChargeResult(ChargeOutcome Outcome, string? ChargeId = null);

public sealed class PaymentClient(HttpClient http, ILogger<PaymentClient> logger)
{
    private sealed record ChargeRequest(string CustomerId, long AmountCents, string Reference);
    private sealed record Charge(string ChargeId, string Status);
    private sealed record ChargeList(List<Charge> Charges);

    /// <summary>
    /// The booking id is both the idempotency key and the reference, so sending this again for the
    /// same booking never takes money twice.
    /// </summary>
    public async Task<ChargeResult> ChargeAsync(Booking booking)
    {
        var reference = booking.Id.ToString();
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "charges")
            {
                Content = JsonContent.Create(new ChargeRequest(booking.CustomerId, booking.AmountCents, reference))
            };
            request.Headers.Add("Idempotency-Key", reference);
            using var response = await http.SendAsync(request);

            if (response.StatusCode == HttpStatusCode.PaymentRequired)
                return new ChargeResult(ChargeOutcome.Declined);

            if (response.StatusCode == HttpStatusCode.Created)
            {
                var charge = await response.Content.ReadFromJsonAsync<Charge>();
                if (charge is { Status: "succeeded" })
                    return new ChargeResult(ChargeOutcome.Succeeded, charge.ChargeId);
            }

            logger.LogWarning("Unexpected answer {Status} charging booking {BookingId}",
                (int)response.StatusCode, booking.Id);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "No answer charging booking {BookingId}", booking.Id);
        }

        return new ChargeResult(ChargeOutcome.Unknown);
    }

    /// <summary>Refunds every charge for the booking that still holds money. Throws if it cannot.</summary>
    public async Task RefundAllAsync(Guid bookingId, CancellationToken ct)
    {
        var list = await http.GetFromJsonAsync<ChargeList>($"charges?reference={bookingId}", ct)
            ?? throw new InvalidOperationException("Empty answer from the payment provider.");

        foreach (var charge in list.Charges.Where(c => c.Status == "succeeded"))
        {
            using var response = await http.PostAsync(
                $"charges/{Uri.EscapeDataString(charge.ChargeId)}/refunds", null, ct);
            response.EnsureSuccessStatusCode();
        }
    }
}
