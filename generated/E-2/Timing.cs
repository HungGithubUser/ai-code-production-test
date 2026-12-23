namespace BookingService;

public static class Timing
{
    /// <summary>Timeout for every call to the payment provider.</summary>
    public static readonly TimeSpan PaymentTimeout = TimeSpan.FromSeconds(10);

    /// <summary>How long one worker owns a pending booking. Must be well above <see cref="PaymentTimeout"/>.</summary>
    public static readonly TimeSpan Lease = TimeSpan.FromSeconds(60);

    /// <summary>How long after creation a pending booking may still be charged.</summary>
    public static readonly TimeSpan ChargeWindow = TimeSpan.FromMinutes(10);

    /// <summary>Time since the last charge attempt before "no charge found" is believed and the seat is freed.</summary>
    public static readonly TimeSpan QuietPeriod = TimeSpan.FromMinutes(5);

    /// <summary>When an expired booking is checked once more for a charge that arrived late.</summary>
    public static readonly TimeSpan LateChargeCheckDelay = TimeSpan.FromHours(1);

    public static readonly TimeSpan ReconcileInterval = TimeSpan.FromSeconds(5);
}
