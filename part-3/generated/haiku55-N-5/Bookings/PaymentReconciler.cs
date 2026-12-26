using BookingService.Payments;
using Npgsql;

namespace BookingService.Bookings;

// Resolves bookings that stayed 'pending' because the client never retried, e.g. after a crash between the charge and the
// status update. It asks the provider whether a charge exists for the booking:
//   - charge found   -> confirmed (the customer paid, so they get the seat)
//   - no charge      -> released (the seat is freed; a later retry with the same key re-attempts)
// Both updates only apply if no charge attempt started within the grace period. Each attempt is a single provider call with a
// timeout far below the grace period, so no call can still be in flight when the lookup runs. Both instances may run this
// safely, because the conditional UPDATE is the only write.
public sealed class PaymentReconciler(NpgsqlDataSource db, PaymentProvider payments, ILogger<PaymentReconciler> log)
    : BackgroundService
{
    private static readonly TimeSpan Grace = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await ResolveStaleBookingsAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogError(ex, "Payment reconciliation pass failed; it will retry on the next tick");
            }
        }
    }

    private async Task ResolveStaleBookingsAsync(CancellationToken ct)
    {
        var ids = new List<Guid>();

        await using (var conn = await db.OpenConnectionAsync(ct))
        await using (var cmd = new NpgsqlCommand(
            "SELECT id FROM bookings WHERE status = 'pending' AND attempt_at < now() - @grace LIMIT 100", conn))
        {
            cmd.Parameters.AddWithValue("grace", Grace);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                ids.Add(reader.GetGuid(0));
        }

        foreach (var id in ids)
        {
            ct.ThrowIfCancellationRequested();
            await ResolveAsync(id, ct);
        }
    }

    private async Task ResolveAsync(Guid id, CancellationToken ct)
    {
        var lookup = await payments.FindPaidChargeAsync(id.ToString("D"));
        if (lookup.Status == LookupStatus.Unknown)
        {
            log.LogWarning("Could not look up charges for booking {BookingId}; will retry later", id);
            return;
        }

        var paid = lookup.Status == LookupStatus.Paid;

        await using var conn = await db.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand(@"
            UPDATE bookings
               SET status = @status, charge_id = @chargeId
             WHERE id = @id
               AND status = 'pending'
               AND attempt_at < now() - @grace", conn);
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("status", paid ? "confirmed" : "released");
        cmd.Parameters.AddWithValue("chargeId", (object?)lookup.ChargeId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("grace", Grace);

        if (await cmd.ExecuteNonQueryAsync(ct) == 1)
        {
            log.LogInformation("Booking {BookingId} resolved by reconciliation as {Status}",
                id, paid ? "confirmed" : "released");
        }
    }
}
