using System.Net;
using System.Text;
using System.Text.Json;

namespace BookingService;

public enum ChargeOutcome
{
    Succeeded,
    Declined,

    /// <summary>The provider is done with this key and answered with an error.</summary>
    Failed,

    /// <summary>The charge may have happened, or may still happen.</summary>
    Unknown,
}

public record ChargeResult(ChargeOutcome Outcome, string? ChargeId = null);

public record Charge(string? ChargeId, string? CustomerId, long AmountCents, string? Reference, string? Status);

public sealed class PaymentClient
{
    private static readonly TimeSpan ChargeTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan LookupTimeout = TimeSpan.FromSeconds(5);

    private readonly HttpClient _http;
    private readonly ILogger<PaymentClient> _logger;

    public PaymentClient(string baseUrl, ILogger<PaymentClient> logger)
    {
        _logger = logger;
        _http = new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(2) })
        {
            BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/"),
        };
    }

    /// <param name="firstSend">This key was certainly never sent before.</param>
    public async Task<ChargeResult> ChargeAsync(Booking booking, bool firstSend)
    {
        try
        {
            using var timeout = new CancellationTokenSource(ChargeTimeout);
            var body = JsonSerializer.Serialize(new
            {
                customerId = booking.CustomerId,
                amountCents = booking.AmountCents,
                reference = Reference(booking),
            });
            using var request = new HttpRequestMessage(HttpMethod.Post, "charges")
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };
            request.Headers.Add("Idempotency-Key", $"{booking.Id}-{booking.Attempt}");

            using var response = await _http.SendAsync(request, timeout.Token);

            if (response.StatusCode == HttpStatusCode.Created)
            {
                var charge = Parse<Charge>(await response.Content.ReadAsStringAsync(timeout.Token));
                return charge is { Status: "succeeded", ChargeId: not null }
                    ? new ChargeResult(ChargeOutcome.Succeeded, charge.ChargeId)
                    : new ChargeResult(ChargeOutcome.Unknown);
            }

            if (response.StatusCode == HttpStatusCode.PaymentRequired)
                return new ChargeResult(ChargeOutcome.Declined);

            _logger.LogWarning("Charge for booking {BookingId}, attempt {Attempt}, was answered with {StatusCode}",
                booking.Id, booking.Attempt, (int)response.StatusCode);
            return new ChargeResult(IsFinalFailure(response, firstSend) ? ChargeOutcome.Failed : ChargeOutcome.Unknown);
        }
        catch (Exception e) when (IsCommunicationError(e))
        {
            _logger.LogWarning(e, "No usable answer to the charge for booking {BookingId}, attempt {Attempt}",
                booking.Id, booking.Attempt);
            return new ChargeResult(ChargeOutcome.Unknown);
        }
    }

    /// <summary>Returns the charges made for the booking, or null when the provider gave no usable answer.</summary>
    public async Task<List<Charge>?> FindChargesAsync(Booking booking)
    {
        try
        {
            using var timeout = new CancellationTokenSource(LookupTimeout);
            var reference = Reference(booking);
            using var response = await _http.GetAsync(
                $"charges?reference={Uri.EscapeDataString(reference)}", timeout.Token);
            response.EnsureSuccessStatusCode();
            var list = Parse<ChargeList>(await response.Content.ReadAsStringAsync(timeout.Token));
            return list?.Charges?.Where(c => c.Reference == reference && c.ChargeId is not null).ToList();
        }
        catch (Exception e) when (IsCommunicationError(e))
        {
            _logger.LogWarning(e, "Could not look up the charges of booking {BookingId}", booking.Id);
            return null;
        }
    }

    // A 500 is the provider's saved answer: repeating the key only repeats the 500.
    // Other errors can come from something in front of the provider, or reject a repeated request while
    // the original is still being processed. They only say something about the charge itself if the key
    // had not been sent before, and gateway errors, timeouts and "key in use" not even then.
    private static bool IsFinalFailure(HttpResponseMessage response, bool firstSend) => response.StatusCode switch
    {
        HttpStatusCode.InternalServerError => true,
        HttpStatusCode.BadGateway or HttpStatusCode.GatewayTimeout
            or HttpStatusCode.RequestTimeout or HttpStatusCode.Conflict => false,
        _ => firstSend && !response.IsSuccessStatusCode,
    };

    private static string Reference(Booking booking) => booking.Id.ToString();

    private static T? Parse<T>(string json) => JsonSerializer.Deserialize<T>(json, JsonSerializerOptions.Web);

    private static bool IsCommunicationError(Exception e) =>
        e is HttpRequestException or OperationCanceledException or IOException or JsonException;

    private sealed record ChargeList(List<Charge>? Charges);
}
