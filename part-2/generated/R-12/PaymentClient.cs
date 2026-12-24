using System.Net;
using System.Text.Json;

namespace BookingService;

public enum ChargeOutcome
{
    Succeeded,
    Declined,
    ServerError, // the provider answered 5xx; it may have saved that answer under the key
    Unknown,     // no usable answer; the charge may or may not have happened
}

public sealed record ChargeResult(ChargeOutcome Outcome, string? ChargeId = null);

public sealed class PaymentClient(IHttpClientFactory clientFactory, ILogger<PaymentClient> logger)
{
    public const string Name = "payments";

    public async Task<ChargeResult> ChargeAsync(Booking booking, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "charges")
        {
            Content = JsonContent.Create(new
            {
                customerId = booking.CustomerId,
                amountCents = booking.AmountCents,
                reference = booking.Id,
            }),
        };
        request.Headers.Add("Idempotency-Key", $"{booking.Id}-{booking.PaymentAttempt}");

        try
        {
            using var client = clientFactory.CreateClient(Name);
            using var response = await client.SendAsync(request, cancellationToken);

            if (response.StatusCode == HttpStatusCode.Created)
            {
                var charge = await response.Content.ReadFromJsonAsync<Charge>(cancellationToken);
                return charge is { ChargeId: not null, Status: "succeeded" }
                    ? new ChargeResult(ChargeOutcome.Succeeded, charge.ChargeId)
                    : new ChargeResult(ChargeOutcome.Unknown);
            }
            if (response.StatusCode == HttpStatusCode.PaymentRequired)
            {
                return new ChargeResult(ChargeOutcome.Declined);
            }

            logger.LogWarning("Charge for booking {BookingId} answered {Status}",
                booking.Id, (int)response.StatusCode);
            return new ChargeResult((int)response.StatusCode >= 500 ? ChargeOutcome.ServerError : ChargeOutcome.Unknown);
        }
        catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException or JsonException)
        {
            logger.LogWarning(exception, "Charge for booking {BookingId} got no usable answer", booking.Id);
            return new ChargeResult(ChargeOutcome.Unknown);
        }
    }

    /// <summary>
    /// Returns the id of the successful charge for this booking, or null if the provider has none.
    /// Throws if the provider cannot be asked.
    /// </summary>
    public async Task<string?> FindSucceededChargeAsync(string bookingId, CancellationToken cancellationToken)
    {
        using var client = clientFactory.CreateClient(Name);
        var list = await client.GetFromJsonAsync<ChargeList>(
            $"charges?reference={Uri.EscapeDataString(bookingId)}", cancellationToken);
        if (list?.Charges is null)
        {
            throw new InvalidOperationException("The payment provider returned no charge list.");
        }

        return list.Charges
            .FirstOrDefault(c => c.Reference == bookingId && c.Status == "succeeded")
            ?.ChargeId;
    }

    private sealed record Charge(string? ChargeId, string? Status, string? Reference);

    private sealed record ChargeList(List<Charge>? Charges);
}
