using System.Text.Json;
using Npgsql;

namespace BookingService;

/// Runs in both instances. Rows are claimed with FOR UPDATE SKIP LOCKED, so each row is handled by one instance at a time.
///
/// - pending older than 5 minutes: if the provider has a succeeded charge for the booking id, confirm it.
///   Otherwise release the hold (status expired). If a charge appears after that check, queue it for refund.
/// - refund_pending: refund the charge. Mark refunded once the provider confirms it.
public sealed class PaymentReconciler(NpgsqlDataSource dataSource, PaymentProviderClient payments, ILogger<PaymentReconciler> log)
    : BackgroundService
{
    private static readonly TimeSpan Period = TimeSpan.FromSeconds(30);

    private sealed record WorkItem(string Id, string Status, string? ChargeId);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Period);
        try
        {
            do
            {
                try
                {
                    await ReconcileOnceAsync(stoppingToken);
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    log.LogError(ex, "Reconciliation pass failed; retrying on the next tick");
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Host is shutting down.
        }
    }

    internal async Task ReconcileOnceAsync(CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        var work = await ClaimWorkAsync(conn, tx, ct);
        foreach (var item in work)
        {
            try
            {
                if (item.Status == "pending")
                {
                    await ResolvePendingAsync(conn, tx, item.Id, ct);
                }
                else
                {
                    await RefundAsync(conn, tx, item, ct);
                }
            }
            catch (Exception ex) when (IsProviderFailure(ex, ct))
            {
                log.LogWarning(ex, "Reconciling booking {BookingId} failed; will retry", item.Id);
            }
        }

        await tx.CommitAsync(ct);
    }

    private static bool IsProviderFailure(Exception ex, CancellationToken ct) =>
        (ex is HttpRequestException or PaymentProviderException or JsonException)
        || (ex is OperationCanceledException && !ct.IsCancellationRequested);

    private static async Task<List<WorkItem>> ClaimWorkAsync(NpgsqlConnection conn, NpgsqlTransaction tx, CancellationToken ct)
    {
        var items = new List<WorkItem>();
        await using var cmd = Sql.Command(
            conn,
            tx,
            @"SELECT id, status, charge_id
              FROM bookings
              WHERE (status = 'pending' AND updated_at < now() - interval '5 minutes')
                 OR status = 'refund_pending'
              ORDER BY updated_at
              LIMIT 50
              FOR UPDATE SKIP LOCKED");

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            items.Add(new WorkItem(
                reader.GetString(0),
                reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2)));
        }

        return items;
    }

    private async Task ResolvePendingAsync(NpgsqlConnection conn, NpgsqlTransaction tx, string bookingId, CancellationToken ct)
    {
        var paid = FindSucceeded(await payments.FindChargesAsync(bookingId, ct));
        if (paid is not null)
        {
            // The seat is held, so confirming cannot exceed capacity.
            await Sql.ExecAsync(
                conn,
                tx,
                "UPDATE bookings SET status = 'confirmed', charge_id = @charge, updated_at = now() WHERE id = @id AND status = 'pending'",
                ct,
                ("charge", paid.ChargeId),
                ("id", bookingId));
            log.LogInformation("Confirmed booking {BookingId} from its provider charge", bookingId);
            return;
        }

        // Nothing was charged: release the hold. The status condition loses to a charge recorded in the meantime.
        var released = await Sql.ExecAsync(
            conn,
            tx,
            "UPDATE bookings SET status = 'expired', updated_at = now() WHERE id = @id AND status = 'pending' AND charge_id IS NULL",
            ct,
            ("id", bookingId));
        if (released == 0)
        {
            return;
        }

        // A request may have charged after the first check and then died before recording it. Look once more.
        paid = FindSucceeded(await payments.FindChargesAsync(bookingId, ct));
        if (paid is not null)
        {
            await Sql.ExecAsync(
                conn,
                tx,
                "UPDATE bookings SET status = 'refund_pending', charge_id = @charge, updated_at = now() WHERE id = @id AND status = 'expired'",
                ct,
                ("charge", paid.ChargeId),
                ("id", bookingId));
            log.LogWarning("Booking {BookingId} was charged after its hold was released; refund queued", bookingId);
        }
    }

    private async Task RefundAsync(NpgsqlConnection conn, NpgsqlTransaction tx, WorkItem item, CancellationToken ct)
    {
        if (item.ChargeId is null)
        {
            log.LogError("Booking {BookingId} is refund_pending but has no charge id", item.Id);
            return;
        }

        var refunded = await payments.RefundAsync(item.ChargeId, ct);
        if (!refunded)
        {
            // The refund may have gone through earlier. The provider's charge list is the source of truth.
            var charges = await payments.FindChargesAsync(item.Id, ct);
            refunded = charges.Any(c => c.ChargeId == item.ChargeId && c.Status == "refunded");
        }

        if (refunded)
        {
            await Sql.ExecAsync(
                conn,
                tx,
                "UPDATE bookings SET status = 'refunded', updated_at = now() WHERE id = @id",
                ct,
                ("id", item.Id));
            log.LogInformation("Refunded charge for booking {BookingId}", item.Id);
        }
    }

    private static ProviderCharge? FindSucceeded(IReadOnlyList<ProviderCharge> charges) =>
        charges.FirstOrDefault(c => c.Status == "succeeded");
}
