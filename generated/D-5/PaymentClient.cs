using System.Net;
using System.Text.Json;

namespace BookingService;

public enum ChargeResult { Succeeded, Declined, Unknown }

public sealed record Charge(string ChargeId, string Status);

public sealed class PaymentClient(HttpClient http, ILogger<PaymentClient> logger)
{
    /// <summary>The booking id serves as both the idempotency key and the reference.</summary>
    public async Task<ChargeResult> ChargeAsync(Guid bookingId, string customerId, long amountCents)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "charges")
            {
                Content = JsonContent.Create(new { customerId, amountCents, reference = bookingId.ToString() })
            };
            request.Headers.Add("Idempotency-Key", bookingId.ToString());

            using var response = await http.SendAsync(request);
            if (response.StatusCode == HttpStatusCode.PaymentRequired)
            {
                return ChargeResult.Declined;
            }

            if (response.IsSuccessStatusCode)
            {
                var charge = await response.Content.ReadFromJsonAsync<Charge>();
                if (charge?.Status == "succeeded")
                {
                    return ChargeResult.Succeeded;
                }
            }

            logger.LogWarning("Unexpected charge response {Status} for booking {BookingId}",
                (int)response.StatusCode, bookingId);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException)
        {
            logger.LogWarning(ex, "Charge outcome unknown for booking {BookingId}", bookingId);
        }

        return ChargeResult.Unknown;
    }

    /// <summary>Refunds every charge for the booking that is still standing. Throws on failure.</summary>
    public async Task RefundAllAsync(Guid bookingId, CancellationToken cancellationToken)
    {
        var list = await http.GetFromJsonAsync<ChargeList>(
            $"charges?reference={bookingId}", cancellationToken)
            ?? throw new InvalidOperationException("Empty response from the payment provider.");

        foreach (var charge in list.Charges.Where(c => c.Status == "succeeded"))
        {
            using var response = await http.PostAsync(
                $"charges/{Uri.EscapeDataString(charge.ChargeId)}/refunds", null, cancellationToken);
            response.EnsureSuccessStatusCode();
            logger.LogInformation("Refunded charge {ChargeId} for booking {BookingId}", charge.ChargeId, bookingId);
        }
    }

    private sealed record ChargeList(List<Charge> Charges);
}
