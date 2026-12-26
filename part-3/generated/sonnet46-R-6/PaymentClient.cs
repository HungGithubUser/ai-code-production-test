using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

public enum ChargeStatus { Succeeded, Declined, InUse, Error }

public record ChargeResult(ChargeStatus Status, string? ChargeId);

public class PaymentClient
{
    private readonly IHttpClientFactory _factory;

    public PaymentClient(IHttpClientFactory factory)
    {
        _factory = factory;
    }

    public async Task<ChargeResult> ChargeAsync(
        string customerId, int amountCents, string reference, string idempotencyKey)
    {
        var client = _factory.CreateClient("payments");
        using var request = new HttpRequestMessage(HttpMethod.Post, "charges");
        request.Headers.Add("Idempotency-Key", idempotencyKey);
        request.Content = JsonContent.Create(new { customerId, amountCents, reference });

        HttpResponseMessage response;
        try
        {
            response = await client.SendAsync(request);
        }
        catch
        {
            return new ChargeResult(ChargeStatus.Error, null);
        }

        using (response)
        {
            if (response.StatusCode == HttpStatusCode.Created)
            {
                var body = await response.Content.ReadFromJsonAsync<JsonElement>();
                var chargeId = body.GetProperty("chargeId").GetString();
                return new ChargeResult(ChargeStatus.Succeeded, chargeId);
            }

            if (response.StatusCode == HttpStatusCode.PaymentRequired)
                return new ChargeResult(ChargeStatus.Declined, null);

            if (response.StatusCode == HttpStatusCode.Conflict)
                return new ChargeResult(ChargeStatus.InUse, null);

            return new ChargeResult(ChargeStatus.Error, null);
        }
    }
}
