using System.Text.Json.Serialization;

namespace BookingService;

public record EventRow(Guid EventId, string Name, int Capacity, int PriceCents);

public record BookingRow(Guid BookingId, Guid EventId, string CustomerId, string Status, string? ChargeId);

public record IdempotencyKeyRow(
    string IdempotencyKey,
    Guid EventId,
    Guid? BookingId,
    string Status,
    int? ResponseStatus,
    string? ResponseBody);

public record CreateEventRequest(
    [property: JsonPropertyName("name")] string? Name,
    [property: JsonPropertyName("capacity")] int Capacity,
    [property: JsonPropertyName("priceCents")] int PriceCents);

public record BookingRequest(
    [property: JsonPropertyName("customerId")] string? CustomerId);

public record ChargeApiRequest(
    [property: JsonPropertyName("customerId")] string CustomerId,
    [property: JsonPropertyName("amountCents")] int AmountCents,
    [property: JsonPropertyName("reference")] string Reference);

public record ChargeApiResponse(
    [property: JsonPropertyName("chargeId")] string ChargeId,
    [property: JsonPropertyName("status")] string Status);

public record ChargesApiResponse(
    [property: JsonPropertyName("charges")] List<ChargeInfo> Charges);

public record ChargeInfo(
    [property: JsonPropertyName("chargeId")] string ChargeId,
    [property: JsonPropertyName("customerId")] string CustomerId,
    [property: JsonPropertyName("amountCents")] int AmountCents,
    [property: JsonPropertyName("reference")] string Reference,
    [property: JsonPropertyName("status")] string Status);

public record ChargeResult(bool Succeeded, string? ChargeId);

public class PaymentProviderException(string message) : Exception(message);
