using System.Net;
using System.Text.Json;

namespace BookingService;

public abstract record ChargeResult
{
    public sealed record Succeeded(string ChargeId) : ChargeResult;

    /// <summary>The provider holds no money for this booking.</summary>
    public sealed record Declined : ChargeResult;

    /// <summary>The customer may or may not have been charged.</summary>
    public sealed record Unknown : ChargeResult;
}

public class PaymentClient(IHttpClientFactory clients, ILogger<PaymentClient> logger)
{
    public const string HttpClientName = "payments";

    private record ChargeResponse(string? ChargeId, string? Status, string? Reference);

    private record ChargeList(List<ChargeResponse>? Charges);

    // The booking id is both the idempotency key and the reference, so every retry sends the same values.
    private static string ReferenceFor(Booking booking) => $"booking-{booking.Id}";

    public async Task<ChargeResult> ChargeAsync(Booking booking)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "charges")
            {
                Content = JsonContent.Create(new
                {
                    customerId = booking.CustomerId,
                    amountCents = booking.AmountCents,
                    reference = ReferenceFor(booking)
                })
            };
            request.Headers.Add("Idempotency-Key", ReferenceFor(booking));

            // No cancellation token from the caller: once sent, we want the answer. The client timeout applies.
            using var response = await clients.CreateClient(HttpClientName).SendAsync(request);

            if (response.StatusCode == HttpStatusCode.PaymentRequired) return new ChargeResult.Declined();

            if (response.IsSuccessStatusCode)
            {
                var charge = await response.Content.ReadFromJsonAsync<ChargeResponse>();
                if (charge is { Status: "succeeded", ChargeId: not null }) return new ChargeResult.Succeeded(charge.ChargeId);
                if (charge is { Status: "refunded" }) return new ChargeResult.Declined();
            }

            logger.LogWarning("Charge for booking {BookingId} has an unknown outcome: HTTP {Status}",
                booking.Id, (int)response.StatusCode);
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or JsonException)
        {
            logger.LogWarning(e, "Charge for booking {BookingId} has an unknown outcome", booking.Id);
        }

        return new ChargeResult.Unknown();
    }

    /// <summary>Refunds every charge still standing for a booking. Returns false if that must be tried again.</summary>
    public async Task<bool> RefundAllAsync(Booking booking)
    {
        try
        {
            var client = clients.CreateClient(HttpClientName);
            var reference = ReferenceFor(booking);
            var list = await client.GetFromJsonAsync<ChargeList>($"charges?reference={Uri.EscapeDataString(reference)}");
            if (list?.Charges is null) return false;

            foreach (var charge in list.Charges)
            {
                if (charge.Reference != reference || charge.Status != "succeeded" || charge.ChargeId is null) continue;

                using var response = await client.PostAsync(
                    $"charges/{Uri.EscapeDataString(charge.ChargeId)}/refunds", content: null);
                if (!response.IsSuccessStatusCode) return false;

                logger.LogWarning("Refunded charge {ChargeId} of declined booking {BookingId}", charge.ChargeId, booking.Id);
            }

            return true;
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or JsonException)
        {
            logger.LogWarning(e, "Could not check charges of booking {BookingId}", booking.Id);
            return false;
        }
    }
}
