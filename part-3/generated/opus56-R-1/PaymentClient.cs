using System.Net;
using System.Text;
using System.Text.Json;

namespace BookingService;

public enum ChargeOutcome
{
    Succeeded,
    Declined,

    /// <summary>The provider refused the request itself (an unexpected 4xx).</summary>
    Rejected,

    /// <summary>500: the provider's own, saved answer for this key.</summary>
    ProviderError,

    /// <summary>Another 5xx, which can also come from a gateway while the provider is still working.</summary>
    Unavailable,

    /// <summary>No usable answer, or the provider is still processing this key.</summary>
    Unknown
}

public sealed record ChargeResult(ChargeOutcome Outcome, string? ChargeId = null);

/// <param name="Ok">False when the provider could not tell whether there is a charge.</param>
public sealed record ChargeLookup(bool Ok, string? ChargeId = null);

public sealed class PaymentClient(HttpClient http, ILogger<PaymentClient> logger)
{
    // Store.Lease must stay longer than ChargeTimeout + 2 * LookupTimeout.
    private static readonly TimeSpan ChargeTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan LookupTimeout = TimeSpan.FromSeconds(5);

    public async Task<ChargeResult> ChargeAsync(Booking booking)
    {
        try
        {
            using var timeout = new CancellationTokenSource(ChargeTimeout);
            var json = JsonSerializer.Serialize(new
            {
                customerId = booking.CustomerId,
                amountCents = booking.AmountCents,
                reference = Reference(booking)
            });
            using var request = new HttpRequestMessage(HttpMethod.Post, "charges")
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
            request.Headers.Add("Idempotency-Key", $"{Reference(booking)}-{booking.Attempt}");

            using var response = await http.SendAsync(request, timeout.Token);
            var status = (int)response.StatusCode;

            if (response.StatusCode == HttpStatusCode.Created)
            {
                using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(timeout.Token));
                return new ChargeResult(
                    ChargeOutcome.Succeeded,
                    body.RootElement.GetProperty("chargeId").GetString()
                        ?? throw new JsonException("chargeId is null."));
            }

            if (response.StatusCode == HttpStatusCode.PaymentRequired)
                return new ChargeResult(ChargeOutcome.Declined);

            logger.LogWarning("Charge for booking {BookingId} was answered with status {Status}", booking.Id, status);
            return new ChargeResult(status switch
            {
                408 or 409 or 429 => ChargeOutcome.Unknown,
                >= 400 and < 500 => ChargeOutcome.Rejected,
                500 => ChargeOutcome.ProviderError,
                > 500 => ChargeOutcome.Unavailable,
                _ => ChargeOutcome.Unknown
            });
        }
        catch (Exception exception)
        {
            // Whatever went wrong, the customer may have been charged.
            logger.LogWarning(exception, "Charge for booking {BookingId} has an unknown outcome", booking.Id);
            return new ChargeResult(ChargeOutcome.Unknown);
        }
    }

    /// <summary>Looks for a successful charge from any attempt for this booking.</summary>
    public async Task<ChargeLookup> FindChargeAsync(Booking booking)
    {
        try
        {
            using var timeout = new CancellationTokenSource(LookupTimeout);
            using var response = await http.GetAsync($"charges?reference={Reference(booking)}", timeout.Token);
            response.EnsureSuccessStatusCode();

            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(timeout.Token));
            foreach (var charge in body.RootElement.GetProperty("charges").EnumerateArray())
            {
                if (charge.GetProperty("status").GetString() == "succeeded"
                    && charge.GetProperty("reference").GetString() == Reference(booking))
                {
                    return new ChargeLookup(true, charge.GetProperty("chargeId").GetString()
                        ?? throw new JsonException("chargeId is null."));
                }
            }

            return new ChargeLookup(true);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Could not look up charges for booking {BookingId}", booking.Id);
            return new ChargeLookup(false);
        }
    }

    private static string Reference(Booking booking) => booking.Id.ToString();
}
