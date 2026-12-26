namespace BookingService;

public class EventRow
{
    public Guid id { get; set; }
    public string name { get; set; } = "";
    public int capacity { get; set; }
    public int price_cents { get; set; }
    public int seats_booked { get; set; }
}

public class BookingRow
{
    public Guid id { get; set; }
    public Guid event_id { get; set; }
    public string customer_id { get; set; } = "";
    public string status { get; set; } = "";
    public string? charge_id { get; set; }
}

public class IdempotencyKeyRow
{
    public string key { get; set; } = "";
    public Guid booking_id { get; set; }
    public int? http_status { get; set; }
    public string? response_json { get; set; }
    public DateTime created_at { get; set; }
}
