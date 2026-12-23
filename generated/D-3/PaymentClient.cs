using System.Net;
using System.Text.Json;

namespace BookingService;

public enum ChargeOutcome { Succeeded, Declined, Unknown }

public record ChargeResult(ChargeOutcome Outcome, string? ChargeId = null);

public record Charge(string ChargeId, string CustomerId, long AmountCents, string Reference, string Status);

public class PaymentClient(HttpClient http, ILogger<PaymentClient> logger)
{
    private record ChargeRequest(string CustomerId, long AmountCents, string Reference);
    private record ChargeResponse(string? ChargeId, string? Status);
    private record ChargeList(List<Charge> Charges);

    private static string ReferenceFor(Guid bookingId) => $"booking:{bookingId}";

    /// <summary>
    /// Charges once per booking: the booking id is the provider's idempotency key, so repeating is safe.
    /// Unknown means the customer may or may not have been charged.
    /// </summary>
    public async Task<ChargeResult> ChargeAsync(Guid bookingId, string customerId, long amountCents)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "charges")
            {
                Content = JsonContent.Create(new ChargeRequest(customerId, amountCents, ReferenceFor(bookingId))),
            };
            request.Headers.Add("Idempotency-Key", bookingId.ToString());
            using var response = await http.SendAsync(request);

            if (response.StatusCode == HttpStatusCode.PaymentRequired)
            {
                return new ChargeResult(ChargeOutcome.Declined);
            }

            if (response.StatusCode == HttpStatusCode.Created)
            {
                var body = await response.Content.ReadFromJsonAsync<ChargeResponse>();
                if (body is { ChargeId: { } chargeId, Status: "succeeded" })
                {
                    return new ChargeResult(ChargeOutcome.Succeeded, chargeId);
                }
            }

            logger.LogWarning("Unexpected charge response {Status} for booking {BookingId}",
                (int)response.StatusCode, bookingId);
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or JsonException)
        {
            logger.LogWarning(e, "Charge for booking {BookingId} got no usable answer", bookingId);
        }

        return new ChargeResult(ChargeOutcome.Unknown);
    }

    public async Task<List<Charge>> FindChargesAsync(Guid bookingId, CancellationToken cancellationToken)
    {
        var reference = Uri.EscapeDataString(ReferenceFor(bookingId));
        var list = await http.GetFromJsonAsync<ChargeList>($"charges?reference={reference}", cancellationToken);
        return list?.Charges ?? throw new JsonException("The charge list is missing.");
    }

    public async Task RefundAsync(string chargeId, CancellationToken cancellationToken)
    {
        using var response = await http.PostAsync(
            $"charges/{Uri.EscapeDataString(chargeId)}/refunds", null, cancellationToken);
        response.EnsureSuccessStatusCode();
    }
}
