using System.Net;
using System.Net.Http.Json;

namespace BookingService;

public enum PaymentOutcome
{
    Succeeded,
    /// <summary>The customer has not been left charged: the card was declined or the charge was refunded.</summary>
    NotCharged,
    /// <summary>The customer may or may not have been charged.</summary>
    Unknown
}

public sealed record PaymentResult(PaymentOutcome Outcome, string? ChargeId = null)
{
    public static readonly PaymentResult Unknown = new(PaymentOutcome.Unknown);
    public static readonly PaymentResult NotCharged = new(PaymentOutcome.NotCharged);
}

public sealed class PaymentClient(HttpClient http, ILogger<PaymentClient> logger)
{
    private sealed record ChargeRequest(string CustomerId, long AmountCents, string Reference);
    private sealed record Charge(string? ChargeId, string? Status, string? Reference);
    private sealed record ChargeList(List<Charge>? Charges);

    /// <summary>
    /// Looks for an earlier charge for this booking. Returns null when the provider has none,
    /// which means it is safe to send the charge (again).
    /// </summary>
    public async Task<PaymentResult?> FindAsync(Booking booking)
    {
        try
        {
            using var response = await http.GetAsync($"charges?reference={Uri.EscapeDataString(booking.Id)}");
            if (response.StatusCode != HttpStatusCode.OK)
            {
                logger.LogWarning("Charge lookup for booking {BookingId} returned {Status}", booking.Id, (int)response.StatusCode);
                return PaymentResult.Unknown;
            }

            var list = await response.Content.ReadFromJsonAsync<ChargeList>();
            if (list?.Charges is null)
            {
                return PaymentResult.Unknown;
            }

            var charges = list.Charges.Where(c => c.Reference == booking.Id).ToList();
            var succeeded = charges.FirstOrDefault(c => c.Status == "succeeded" && c.ChargeId is not null);
            if (succeeded is not null)
            {
                return new PaymentResult(PaymentOutcome.Succeeded, succeeded.ChargeId);
            }
            if (charges.Count == 0)
            {
                return null;
            }
            return charges.All(c => c.Status == "refunded") ? PaymentResult.NotCharged : PaymentResult.Unknown;
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "Charge lookup for booking {BookingId} failed", booking.Id);
            return PaymentResult.Unknown;
        }
    }

    public async Task<PaymentResult> ChargeAsync(Booking booking)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "charges")
            {
                Content = JsonContent.Create(new ChargeRequest(booking.CustomerId, booking.AmountCents, booking.Id))
            };
            // Derived from the saved booking, so every attempt sends the same key.
            request.Headers.Add("Idempotency-Key", $"booking-{booking.Id}");

            // No cancellation token from the caller: only the client timeout ends this call.
            using var response = await http.SendAsync(request);

            if (response.StatusCode == HttpStatusCode.PaymentRequired)
            {
                return PaymentResult.NotCharged;
            }

            if (response.IsSuccessStatusCode)
            {
                var charge = await response.Content.ReadFromJsonAsync<Charge>();
                if (charge is { Status: "succeeded", ChargeId: not null })
                {
                    return new PaymentResult(PaymentOutcome.Succeeded, charge.ChargeId);
                }
                if (charge is { Status: "refunded" })
                {
                    return PaymentResult.NotCharged;
                }
            }

            logger.LogWarning("Charge for booking {BookingId} returned {Status}", booking.Id, (int)response.StatusCode);
            return PaymentResult.Unknown;
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "Charge for booking {BookingId} failed", booking.Id);
            return PaymentResult.Unknown;
        }
    }
}
