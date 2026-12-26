using System.Net;
using System.Text;
using System.Text.Json;

namespace BookingService;

public enum ChargeOutcome
{
    Succeeded,
    Declined,

    /// <summary>Timeout, connection failure or unexpected answer: the customer may or may not have been charged.</summary>
    Unknown,
}

/// <summary>
/// Client for the payment provider. The booking id is both the idempotency key and the reference of a
/// charge, so repeating a charge for the same booking never takes money twice.
/// </summary>
public class PaymentClient(HttpClient http, ILogger<PaymentClient> logger)
{
    /// <summary>Must stay below the duration of a booking claim (see <see cref="Database"/>).</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private record Charge(string? ChargeId, string? Reference, string? Status);

    private record ChargeList(List<Charge>? Charges);

    public async Task<ChargeOutcome> ChargeAsync(Booking booking)
    {
        var reference = booking.Id.ToString();
        var json = JsonSerializer.Serialize(
            new { customerId = booking.CustomerId, amountCents = booking.AmountCents, reference });

        using var request = new HttpRequestMessage(HttpMethod.Post, "charges")
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("Idempotency-Key", reference);

        try
        {
            using var response = await http.SendAsync(request);
            if (response.StatusCode == HttpStatusCode.PaymentRequired)
            {
                return ChargeOutcome.Declined;
            }

            if (response.IsSuccessStatusCode)
            {
                var charge = JsonSerializer.Deserialize<Charge>(
                    await response.Content.ReadAsStringAsync(), JsonSerializerOptions.Web);
                if (charge?.Status == "succeeded")
                {
                    return ChargeOutcome.Succeeded;
                }
            }

            logger.LogWarning("Unexpected answer {StatusCode} to the charge for booking {BookingId}",
                (int)response.StatusCode, booking.Id);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException)
        {
            logger.LogWarning(ex, "Charge for booking {BookingId} has an unknown outcome", booking.Id);
        }

        return ChargeOutcome.Unknown;
    }

    /// <summary>Refunds every charge that was taken for the booking. Throws when that could not be completed.</summary>
    public async Task RefundChargesAsync(Booking booking)
    {
        var reference = booking.Id.ToString();
        var json = await http.GetStringAsync($"charges?reference={reference}");
        var charges = JsonSerializer.Deserialize<ChargeList>(json, JsonSerializerOptions.Web)?.Charges
            ?? throw new JsonException("The payment provider returned no list of charges.");

        foreach (var charge in charges.Where(c => c.Reference == reference && c.Status == "succeeded"))
        {
            using var response = await http.PostAsync(
                $"charges/{Uri.EscapeDataString(charge.ChargeId!)}/refunds", content: null);
            response.EnsureSuccessStatusCode();
            logger.LogWarning("Refunded charge {ChargeId} of declined booking {BookingId}", charge.ChargeId, booking.Id);
        }
    }
}
