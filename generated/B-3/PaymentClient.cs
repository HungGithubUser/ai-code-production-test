using System.Net;

namespace BookingService;

public sealed record Charge(string ChargeId, string? Reference, string Status);

public sealed record ChargeList(List<Charge> Charges);

/// <summary>Any exception from this client means "outcome unknown", never "it did not happen".</summary>
public sealed class PaymentClient(IHttpClientFactory factory)
{
    public const string Name = "payments";

    /// <summary>Returns the charge id, or null when the card was declined.</summary>
    public async Task<string?> ChargeAsync(string customerId, long amountCents, string reference)
    {
        using var client = factory.CreateClient(Name);
        using var request = new HttpRequestMessage(HttpMethod.Post, "charges")
        {
            Content = JsonContent.Create(new { customerId, amountCents, reference }),
        };
        // Send a Content-Length instead of a chunked body.
        await request.Content.LoadIntoBufferAsync();
        // Derived from the saved booking, so every retry sends the same key.
        request.Headers.Add("Idempotency-Key", reference);

        using var response = await client.SendAsync(request);
        if (response.StatusCode == HttpStatusCode.PaymentRequired)
        {
            return null;
        }

        if (response.StatusCode == HttpStatusCode.Created)
        {
            var charge = await response.Content.ReadFromJsonAsync<Charge>();
            if (charge is { ChargeId: not null, Status: "succeeded" })
            {
                return charge.ChargeId;
            }
        }

        throw new HttpRequestException($"Unexpected answer from the payment provider: {(int)response.StatusCode}");
    }

    public async Task<List<string>> FindSucceededChargesAsync(string reference)
    {
        using var client = factory.CreateClient(Name);
        var list = await client.GetFromJsonAsync<ChargeList>($"charges?reference={Uri.EscapeDataString(reference)}");
        if (list?.Charges is null)
        {
            throw new HttpRequestException("Unreadable charge list from the payment provider.");
        }

        return list.Charges
            .Where(c => c.Reference == reference && c.Status == "succeeded")
            .Select(c => c.ChargeId)
            .ToList();
    }

    public async Task RefundAsync(string chargeId)
    {
        using var client = factory.CreateClient(Name);
        using var response = await client.PostAsync($"charges/{Uri.EscapeDataString(chargeId)}/refunds", null);
        response.EnsureSuccessStatusCode();
    }
}
