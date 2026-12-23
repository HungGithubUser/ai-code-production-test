using System.Net;

namespace BookingService;

public enum ChargeOutcome
{
    Succeeded,
    Declined,

    /// <summary>Timeout, 5xx or unexpected answer: money may or may not have been taken.</summary>
    Unknown
}

public sealed record ChargeResult(ChargeOutcome Outcome, string? ChargeId = null);

public sealed record Charge(string ChargeId, string Status);

public sealed class PaymentClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly ILogger<PaymentClient> _logger;

    public PaymentClient(string baseUrl, ILogger<PaymentClient> logger)
    {
        _logger = logger;
        _http = new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(2) })
        {
            BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/"),
            Timeout = TimeSpan.FromSeconds(10)
        };
    }

    // Used both as the idempotency key and the searchable reference. Derived from the saved booking.
    public static string ReferenceFor(Guid bookingId) => $"booking-{bookingId:N}";

    public async Task<ChargeResult> ChargeAsync(Booking booking)
    {
        var reference = ReferenceFor(booking.Id);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "charges")
            {
                Content = JsonContent.Create(new
                {
                    customerId = booking.CustomerId,
                    amountCents = booking.AmountCents,
                    reference
                })
            };
            request.Headers.Add("Idempotency-Key", reference);

            using var response = await _http.SendAsync(request);
            if (response.StatusCode == HttpStatusCode.PaymentRequired)
            {
                return new ChargeResult(ChargeOutcome.Declined);
            }

            if (response.StatusCode == HttpStatusCode.Created)
            {
                var charge = await response.Content.ReadFromJsonAsync<Charge>();
                if (charge is { Status: "succeeded", ChargeId: not null })
                {
                    return new ChargeResult(ChargeOutcome.Succeeded, charge.ChargeId);
                }
            }

            _logger.LogWarning("Unexpected answer {Status} charging {Reference}", (int)response.StatusCode, reference);
        }
        catch (Exception e)
        {
            _logger.LogWarning(e, "Charge {Reference} has an unknown outcome", reference);
        }

        return new ChargeResult(ChargeOutcome.Unknown);
    }

    /// <summary>Null when the provider could not be asked.</summary>
    public async Task<IReadOnlyList<Charge>?> FindChargesAsync(Guid bookingId)
    {
        var reference = ReferenceFor(bookingId);
        try
        {
            var list = await _http.GetFromJsonAsync<ChargeList>($"charges?reference={Uri.EscapeDataString(reference)}");
            return list?.Charges;
        }
        catch (Exception e)
        {
            _logger.LogWarning(e, "Could not look up charges for {Reference}", reference);
            return null;
        }
    }

    public async Task<bool> RefundAsync(string chargeId)
    {
        try
        {
            using var response = await _http.PostAsync($"charges/{Uri.EscapeDataString(chargeId)}/refunds", null);
            if (response.StatusCode == HttpStatusCode.Created)
            {
                return true;
            }

            _logger.LogWarning("Unexpected answer {Status} refunding {ChargeId}", (int)response.StatusCode, chargeId);
        }
        catch (Exception e)
        {
            _logger.LogWarning(e, "Refund of {ChargeId} has an unknown outcome", chargeId);
        }

        return false;
    }

    public void Dispose() => _http.Dispose();

    private sealed record ChargeList(List<Charge>? Charges);
}
