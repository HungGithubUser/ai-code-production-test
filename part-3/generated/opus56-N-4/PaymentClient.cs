using System.Net;
using System.Text;
using System.Text.Json;

namespace BookingService;

public enum PaymentOutcome
{
    Succeeded,
    Declined,

    /// <summary>No usable answer: the customer may or may not have been charged.</summary>
    Unknown
}

public sealed record PaymentResult(PaymentOutcome Outcome, string? ChargeId = null);

public sealed class PaymentClient(IHttpClientFactory httpClientFactory, ILogger<PaymentClient> logger)
{
    public const string HttpClientName = "payments";
    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Charges the customer for the booking. The booking ID is the provider's idempotency key,
    /// so repeating this for the same booking never takes money twice.
    /// </summary>
    public async Task<PaymentResult> ChargeAsync(Booking booking)
    {
        try
        {
            var client = httpClientFactory.CreateClient(HttpClientName);
            var reference = booking.Id.ToString();

            using var request = new HttpRequestMessage(HttpMethod.Post, "charges");
            request.Headers.Add("Idempotency-Key", reference);
            request.Content = new StringContent(
                JsonSerializer.Serialize(
                    new { customerId = booking.CustomerId, amountCents = booking.AmountCents, reference }),
                Encoding.UTF8,
                "application/json");

            using var response = await client.SendAsync(request);

            if (response.StatusCode == HttpStatusCode.PaymentRequired)
            {
                // An earlier attempt without an answer may still have charged the customer.
                return booking.Attempts > 1
                    ? await FindChargeAsync(client, reference)
                    : new PaymentResult(PaymentOutcome.Declined);
            }

            response.EnsureSuccessStatusCode();
            var charge = await response.Content.ReadFromJsonAsync<Charge>();
            if (charge is { ChargeId: not null, Status: "succeeded" })
            {
                return new PaymentResult(PaymentOutcome.Succeeded, charge.ChargeId);
            }

            logger.LogError("Unexpected answer from the payment provider for booking {BookingId}", booking.Id);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Payment outcome unknown for booking {BookingId}", booking.Id);
        }

        return new PaymentResult(PaymentOutcome.Unknown);
    }

    private static async Task<PaymentResult> FindChargeAsync(HttpClient client, string reference)
    {
        var list = await client.GetFromJsonAsync<ChargeList>($"charges?reference={Uri.EscapeDataString(reference)}");
        if (list?.Charges is null)
        {
            throw new JsonException("The payment provider returned no list of charges.");
        }

        var charge = list.Charges.FirstOrDefault(c => c.Reference == reference && c.Status == "succeeded");
        return charge?.ChargeId is null
            ? new PaymentResult(PaymentOutcome.Declined)
            : new PaymentResult(PaymentOutcome.Succeeded, charge.ChargeId);
    }

    private sealed record Charge(string? ChargeId, string? Reference, string? Status);

    private sealed record ChargeList(List<Charge>? Charges);
}
