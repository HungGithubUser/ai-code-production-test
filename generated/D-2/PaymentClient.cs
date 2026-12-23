using System.Net;
using System.Text;
using System.Text.Json;

namespace BookingService;

public enum ChargeOutcome { Succeeded, Declined, Refunded }

public sealed record ChargeResult(ChargeOutcome Outcome, string? ChargeId = null);

public sealed record Charge(string ChargeId, string CustomerId, int AmountCents, string Reference, string Status);

/// <summary>The provider could not be reached or gave an unusable answer: money may or may not have moved.</summary>
public sealed class PaymentUnavailableException(string message, Exception? inner = null)
    : Exception(message, inner);

public sealed class PaymentClient(HttpClient http)
{
    private sealed record ChargeResponse(string? ChargeId, string? Status);

    private sealed record ChargeList(List<Charge>? Charges);

    /// <summary>The booking id is both reference and idempotency key, so repeating the call is safe.</summary>
    public static string Reference(Guid bookingId) => $"booking:{bookingId}";

    public Task<ChargeResult> ChargeAsync(Booking booking) => CallAsync(async () =>
    {
        var body = JsonSerializer.Serialize(
            new
            {
                customerId = booking.CustomerId,
                amountCents = booking.AmountCents,
                reference = Reference(booking.Id),
            },
            JsonSerializerOptions.Web);

        using var request = new HttpRequestMessage(HttpMethod.Post, "charges")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("Idempotency-Key", Reference(booking.Id));

        using var response = await http.SendAsync(request);
        if (response.StatusCode == HttpStatusCode.PaymentRequired)
            return new ChargeResult(ChargeOutcome.Declined);

        response.EnsureSuccessStatusCode();
        var charge = await response.Content.ReadFromJsonAsync<ChargeResponse>();
        return charge switch
        {
            { Status: "succeeded", ChargeId: { } id } => new ChargeResult(ChargeOutcome.Succeeded, id),
            { Status: "refunded", ChargeId: { } id } => new ChargeResult(ChargeOutcome.Refunded, id),
            _ => throw new PaymentUnavailableException("Unexpected charge response."),
        };
    });

    /// <summary>The charges for a booking that currently hold the customer's money.</summary>
    public Task<List<Charge>> FindSucceededAsync(Guid bookingId) => CallAsync(async () =>
    {
        var reference = Reference(bookingId);
        var list = await http.GetFromJsonAsync<ChargeList>($"charges?reference={Uri.EscapeDataString(reference)}");
        if (list?.Charges is null)
            throw new PaymentUnavailableException("Unexpected charge list response.");
        return list.Charges.Where(c => c.Reference == reference && c.Status == "succeeded").ToList();
    });

    public Task RefundAsync(string chargeId) => CallAsync(async () =>
    {
        using var response = await http.PostAsync($"charges/{Uri.EscapeDataString(chargeId)}/refunds", null);
        response.EnsureSuccessStatusCode();
        return true;
    });

    private static async Task<T> CallAsync<T>(Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or JsonException
                                      or IOException or NotSupportedException)
        {
            throw new PaymentUnavailableException("Payment provider call failed.", e);
        }
    }
}
