namespace BookingService.Bookings;

public sealed class BookingOptions
{
    public const string SectionName = "Bookings";

    /// <summary>
    /// How long a reserved booking may sit without an answer before the reconciler checks the
    /// provider and releases the seat. Must be well above the payment HTTP timeout (15 s).
    /// </summary>
    public int StaleAfterSeconds { get; set; } = 600;

    public int ReconcileIntervalSeconds { get; set; } = 30;
}
