using System.Net;
using System.Text.Json;

namespace BookingService;

public enum ChargeOutcome
{
    Succeeded,
    Declined,

    /// <summary>Timeout, server error or unreadable answer: money may or may not have been taken.</summary>
    Unknown,
}

public sealed record ChargeResult(ChargeOutcome Outcome, string? ChargeId = null);

public sealed record Charge(string ChargeId, string CustomerId, int AmountCents, string Reference, string Status);

public sealed class PaymentClient(HttpClient http, ILogger<PaymentClient> logger)
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private sealed record ChargeResponse(string? ChargeId, string? Status);

    private sealed record ChargeList(List<Charge>? Charges);

    /// <summary>
    /// Charges for a booking. The booking id is both the idempotency key, so repeating the
    /// call never charges twice, and the reference, so the charge can be found again.
    /// </summary>
    public async Task<ChargeResult> ChargeAsync(Guid bookingId, string customerId, int amountCents)
    {
        var reference = bookingId.ToString();
        using var request = new HttpRequestMessage(HttpMethod.Post, "charges")
        {
            Content = JsonContent.Create(new { customerId, amountCents, reference }),
        };
        request.Headers.Add("Idempotency-Key", reference);

        try
        {
            using var response = await http.SendAsync(request);
            if (response.StatusCode == HttpStatusCode.PaymentRequired)
                return new ChargeResult(ChargeOutcome.Declined);

            if (response.IsSuccessStatusCode)
            {
                var body = await response.Content.ReadFromJsonAsync<ChargeResponse>();
                if (body is { Status: "succeeded", ChargeId: not null })
                    return new ChargeResult(ChargeOutcome.Succeeded, body.ChargeId);
            }

            logger.LogWarning("Charge for booking {BookingId} got an unexpected answer: {StatusCode}",
                bookingId, (int)response.StatusCode);
        }
        catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException
            or JsonException or IOException)
        {
            logger.LogWarning(exception, "Charge for booking {BookingId} has an unknown outcome", bookingId);
        }

        return new ChargeResult(ChargeOutcome.Unknown);
    }

    /// <summary>Refunds every charge made for a booking that has not been refunded yet.</summary>
    public async Task RefundAllAsync(Guid bookingId, CancellationToken cancellationToken)
    {
        var reference = bookingId.ToString();
        var list = await http.GetFromJsonAsync<ChargeList>(
            $"charges?reference={Uri.EscapeDataString(reference)}", cancellationToken);

        foreach (var charge in list?.Charges ?? throw new JsonException("Charge list is missing."))
        {
            if (charge.Reference != reference || charge.Status != "succeeded")
                continue;

            using var response = await http.PostAsync(
                $"charges/{Uri.EscapeDataString(charge.ChargeId)}/refunds", content: null, cancellationToken);
            response.EnsureSuccessStatusCode();
            logger.LogInformation("Refunded charge {ChargeId} of abandoned booking {BookingId}",
                charge.ChargeId, bookingId);
        }
    }
}
