using System.Net;
using System.Text;
using System.Text.Json;

namespace BookingService;

public enum PaymentOutcome
{
    /// <summary>The customer was charged.</summary>
    Succeeded,

    /// <summary>The provider refused; no money was taken.</summary>
    Declined,

    /// <summary>The attempt failed and is certain not to have taken money.</summary>
    NotCharged,

    /// <summary>The customer may or may not have been charged, now or in a moment.</summary>
    Unknown,
}

public sealed record PaymentResult(PaymentOutcome Outcome, string? ChargeId = null);

/// <summary>
/// Gets the payment of one booking attempt to a known result.
///
/// Every attempt has its own provider key ("{bookingId}-{attempt}"), so sending it again never charges twice.
/// All attempts share the booking id as reference, so a charge can be found again even after the provider
/// has dropped the key (24 hours). A new attempt, with a new key, only starts after NotCharged.
/// </summary>
public sealed class PaymentClient(Uri baseUrl, ILogger<PaymentClient> logger)
{
    /// <summary>Upper bound for one SettleAsync call. Must stay below the lease in BookingStore.</summary>
    public static readonly TimeSpan SettleBudget = TimeSpan.FromSeconds(25);

    private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(500);

    private readonly HttpClient _http =
        new(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) })
        {
            BaseAddress = baseUrl,
            Timeout = Timeout.InfiniteTimeSpan, // each call has its own timeout below
        };

    public async Task<PaymentResult> SettleAsync(BookingWork work)
    {
        using var budget = new CancellationTokenSource(SettleBudget);
        try
        {
            return await SettleAsync(work, budget.Token);
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or JsonException)
        {
            logger.LogWarning(e, "Payment result of booking {BookingId} is not known yet", work.BookingId);
            return new PaymentResult(PaymentOutcome.Unknown);
        }
    }

    private async Task<PaymentResult> SettleAsync(BookingWork work, CancellationToken budget)
    {
        // The key may be gone at the provider if the earlier send was long ago, so look before sending again.
        if ((work.Resumed || work.Attempt > 1) && await FindChargeAsync(work, budget) is { } earlier)
            return earlier;

        // True while a request of this attempt may still be under way without us having seen its answer.
        var inDoubt = work.Resumed;

        while (true)
        {
            HttpStatusCode status;
            string body;
            try
            {
                (status, body) = await PostChargeAsync(work, budget);
            }
            catch (HttpRequestException e) when (!inDoubt && NeverSent(e))
            {
                logger.LogWarning(e, "Payment provider unreachable for booking {BookingId}", work.BookingId);
                return new PaymentResult(PaymentOutcome.NotCharged);
            }
            catch (Exception e) when (e is HttpRequestException or OperationCanceledException)
            {
                // Same key again: gives the saved answer, or 409 while the first request is still running.
                logger.LogWarning(e, "No answer to the charge for booking {BookingId}", work.BookingId);
                inDoubt = true;
                await Task.Delay(RetryDelay, budget);
                continue;
            }

            if ((int)status is >= 200 and < 300)
                return new PaymentResult(PaymentOutcome.Succeeded, ReadChargeId(body));

            if (status == HttpStatusCode.PaymentRequired)
                return new PaymentResult(PaymentOutcome.Declined);

            if (status == HttpStatusCode.Conflict)
            {
                inDoubt = true;
                await Task.Delay(RetryDelay, budget);
                continue;
            }

            logger.LogWarning("Payment provider answered {Status} for booking {BookingId}", (int)status, work.BookingId);

            // An error answer does not say whether money was taken; the list of charges does.
            if (await FindChargeAsync(work, budget) is { } found)
                return found;

            // A gateway answers these on its own while the provider may still be working.
            if (status is HttpStatusCode.BadGateway or HttpStatusCode.GatewayTimeout)
                inDoubt = true;

            // "No charge" is only final when none can still appear. A 500 is the provider's own answer for
            // this key. Other errors may have been given before it looked at the key, so they say nothing
            // about an earlier request that we lost track of.
            var final = status == HttpStatusCode.InternalServerError || !inDoubt || work.AttemptIsOld;
            return new PaymentResult(final ? PaymentOutcome.NotCharged : PaymentOutcome.Unknown);
        }
    }

    private async Task<(HttpStatusCode Status, string Body)> PostChargeAsync(BookingWork work, CancellationToken budget)
    {
        var json = JsonSerializer.Serialize(new
        {
            customerId = work.CustomerId,
            amountCents = work.AmountCents,
            reference = work.BookingId.ToString(),
        });
        using var request = new HttpRequestMessage(HttpMethod.Post, "charges")
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("Idempotency-Key", $"{work.BookingId}-{work.Attempt}");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(budget);
        timeout.CancelAfter(CallTimeout);
        using var response = await _http.SendAsync(request, timeout.Token);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(timeout.Token));
    }

    /// <summary>Null when the provider has no charge for this booking. Throws when it cannot tell.</summary>
    private async Task<PaymentResult?> FindChargeAsync(BookingWork work, CancellationToken budget)
    {
        var reference = work.BookingId.ToString();

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(budget);
        timeout.CancelAfter(CallTimeout);
        using var response = await _http.GetAsync($"charges?reference={reference}", timeout.Token);
        response.EnsureSuccessStatusCode();

        var list = JsonSerializer.Deserialize<ChargeList>(
            await response.Content.ReadAsStringAsync(timeout.Token), JsonSerializerOptions.Web);
        if (list?.Charges is null)
            throw new JsonException("The payment provider returned no list of charges.");

        var charges = list.Charges.Where(c => c.Reference == reference).ToList();
        if (charges.Find(c => c.Status == "succeeded") is { } paid)
            return new PaymentResult(PaymentOutcome.Succeeded, paid.ChargeId);

        // Refunded outside this service: the customer has the money back, so there is no paid booking.
        // Sending the key again would only repeat the old "succeeded" answer.
        return charges.Count > 0 ? new PaymentResult(PaymentOutcome.Declined) : null;
    }

    private static bool NeverSent(HttpRequestException e) => e.HttpRequestError
        is HttpRequestError.ConnectionError
        or HttpRequestError.NameResolutionError
        or HttpRequestError.SecureConnectionError;

    private string? ReadChargeId(string body)
    {
        try
        {
            return JsonSerializer.Deserialize<Charge>(body, JsonSerializerOptions.Web)?.ChargeId;
        }
        catch (JsonException e)
        {
            // The status already says that the customer was charged; the id is only for our records.
            logger.LogWarning(e, "Charge succeeded but its body could not be read");
            return null;
        }
    }

    private sealed record ChargeList(List<Charge>? Charges);

    private sealed record Charge(string? ChargeId, string? Reference, string? Status);
}
