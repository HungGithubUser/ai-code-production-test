using System.Net;
using System.Text.Json;

namespace BookingService;

public abstract record ChargeResult
{
    public sealed record Succeeded(string ChargeId) : ChargeResult;

    public sealed record Declined : ChargeResult;

    /// <summary>We cannot tell whether money was taken.</summary>
    public sealed record Unknown(string Reason) : ChargeResult;
}

public sealed class PaymentClient(HttpClient http)
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    public async Task<ChargeResult> ChargeAsync(Booking booking)
    {
        // Derived from the saved booking, so every retry, from any instance, sends the same key.
        var key = $"booking-{booking.Id:N}";
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "charges")
            {
                Content = JsonContent.Create(new
                {
                    customerId = booking.CustomerId,
                    amountCents = booking.AmountCents,
                    reference = key,
                }),
            };
            request.Headers.Add("Idempotency-Key", key);

            using var response = await http.SendAsync(request);
            if (response.StatusCode == HttpStatusCode.PaymentRequired)
            {
                return new ChargeResult.Declined();
            }

            if (response.StatusCode == HttpStatusCode.Created)
            {
                var charge = await response.Content.ReadFromJsonAsync<ChargeResponse>();
                if (charge is { ChargeId: not null, Status: "succeeded" })
                {
                    return new ChargeResult.Succeeded(charge.ChargeId);
                }
            }

            return new ChargeResult.Unknown($"Unexpected answer with status {(int)response.StatusCode}");
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or IOException)
        {
            // OperationCanceledException here is the client timeout.
            return new ChargeResult.Unknown(ex.Message);
        }
    }

    private sealed record ChargeResponse(string? ChargeId, string? Status);
}
