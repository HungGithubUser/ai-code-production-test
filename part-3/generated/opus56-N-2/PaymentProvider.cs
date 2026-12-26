using System.Net;
using System.Text;
using System.Text.Json;

namespace BookingService;

public enum ChargeOutcome
{
    Succeeded,
    Declined,

    /// <summary>Timeout, connection error or unexpected answer: the customer may or may not have been charged.</summary>
    Unknown,
}

public record ChargeResult(ChargeOutcome Outcome, string? ChargeId = null);

public sealed class PaymentProvider
{
    /// <summary>Must stay well below <see cref="BookingStore.LeaseDuration"/>, which covers two calls.</summary>
    private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(10);

    private readonly HttpClient _http;
    private readonly ILogger<PaymentProvider> _logger;

    public PaymentProvider(string baseUrl, ILogger<PaymentProvider> logger)
    {
        _logger = logger;
        _http = new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(2) })
        {
            BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/"),
            Timeout = CallTimeout,
        };
    }

    /// <summary>
    /// Charges for a booking. The booking id is both the provider's idempotency key and the
    /// reference, so repeating the call never takes money twice.
    /// </summary>
    public async Task<ChargeResult> ChargeAsync(Booking booking)
    {
        var reference = booking.Id.ToString();
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "charges");
            request.Headers.Add("Idempotency-Key", reference);
            request.Content = new StringContent(
                JsonSerializer.Serialize(new
                {
                    customerId = booking.CustomerId,
                    amountCents = booking.AmountCents,
                    reference,
                }),
                Encoding.UTF8,
                "application/json");

            using var response = await _http.SendAsync(request);
            if (response.StatusCode == HttpStatusCode.PaymentRequired)
                return new ChargeResult(ChargeOutcome.Declined);

            if (response.IsSuccessStatusCode)
            {
                var charge = await response.Content.ReadFromJsonAsync<Charge>();
                if (charge is { ChargeId: not null, Status: "succeeded" })
                    return new ChargeResult(ChargeOutcome.Succeeded, charge.ChargeId);
            }

            _logger.LogWarning("Unexpected answer {Status} to the charge for booking {BookingId}",
                (int)response.StatusCode, booking.Id);
        }
        catch (Exception e) when (IsCallFailure(e))
        {
            _logger.LogWarning(e, "Charge call failed for booking {BookingId}", booking.Id);
        }

        return new ChargeResult(ChargeOutcome.Unknown);
    }

    /// <summary>Ids of the non-refunded charges for a booking, or null when the provider gave no usable answer.</summary>
    public async Task<IReadOnlyList<string>?> FindChargesAsync(Guid bookingId)
    {
        var reference = bookingId.ToString();
        try
        {
            using var response = await _http.GetAsync($"charges?reference={reference}");
            if (response.StatusCode == HttpStatusCode.OK)
            {
                var list = await response.Content.ReadFromJsonAsync<ChargeList>();
                if (list?.Charges is not null)
                {
                    return list.Charges
                        .Where(c => c.Reference == reference && c.Status == "succeeded" && c.ChargeId is not null)
                        .Select(c => c.ChargeId!)
                        .ToList();
                }
            }

            _logger.LogWarning("Unexpected answer {Status} to the charge lookup for booking {BookingId}",
                (int)response.StatusCode, bookingId);
        }
        catch (Exception e) when (IsCallFailure(e))
        {
            _logger.LogWarning(e, "Charge lookup failed for booking {BookingId}", bookingId);
        }

        return null;
    }

    public async Task<bool> RefundAsync(string chargeId)
    {
        try
        {
            using var response = await _http.PostAsync($"charges/{Uri.EscapeDataString(chargeId)}/refunds", null);
            if (response.IsSuccessStatusCode)
                return true;

            _logger.LogWarning("Unexpected answer {Status} to the refund of charge {ChargeId}",
                (int)response.StatusCode, chargeId);
        }
        catch (Exception e) when (IsCallFailure(e))
        {
            _logger.LogWarning(e, "Refund call failed for charge {ChargeId}", chargeId);
        }

        return false;
    }

    // HttpClient reports a timeout as OperationCanceledException.
    private static bool IsCallFailure(Exception e) =>
        e is HttpRequestException or OperationCanceledException or JsonException
            or IOException or NotSupportedException or InvalidOperationException;

    private sealed record Charge(string? ChargeId, string? Reference, string? Status);

    private sealed record ChargeList(List<Charge>? Charges);
}
