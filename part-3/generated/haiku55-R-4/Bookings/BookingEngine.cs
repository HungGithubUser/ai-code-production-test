using BookingService.Payments;
using Npgsql;

namespace BookingService.Bookings;

/// <summary>
/// Books a seat and charges for it.
///
/// Every booking is a row in booking_requests, keyed by the client's Idempotency-Key:
///   pending   seat held, payment outcome not known yet
///   confirmed seat held, charge succeeded
///   declined  no seat, no charge
///   sold_out  no seat, no charge
///
/// Seat rule: a pending row is inserted only while (pending + confirmed) &lt; capacity, under a row
/// lock on the event, so the confirmed count can never exceed capacity.
///
/// Charge rule: the seat is held before the charge, so a successful charge always has a seat to
/// confirm. Before every charge attempt we look up charges by reference (the booking id), so a
/// charge made by an earlier attempt is found and reused instead of repeated.
///
/// Concurrency: a pending row is worked on only while its lease is held (lease_until in the
/// future, using the database clock). This keeps two instances, or a client retry and the
/// reconciler, from talking to the provider for the same booking at the same time.
///
/// Provider keys: each attempt uses "{bookingId}:{attempt}". The attempt number only moves on
/// when the provider has answered with a saved 500, which is final for that key. Timeouts and
/// other unknown outcomes keep the same key, so the provider answers 409 or repeats its
/// saved answer and never charges twice.
/// </summary>
public sealed class BookingEngine(NpgsqlDataSource db, PaymentProviderClient payments, ILogger<BookingEngine> log)
{
    /// <summary>Client request path: create or return the booking for this key, then drive it forward.</summary>
    public async Task<ApiResult> BookAsync(string eventId, string idempotencyKey, string customerId, CancellationToken ct)
    {
        var (early, row) = await ClaimAsync(eventId, idempotencyKey, customerId, ct);
        if (early is not null)
            return early;

        return await ResumeAsync(row!, ct);
    }

    /// <summary>Background path: drive pending bookings whose lease has expired (for example after a crash).</summary>
    public async Task ResumeStalePendingAsync(int batchSize, CancellationToken ct)
    {
        var keys = new List<string>();
        await using (var conn = await db.OpenConnectionAsync(ct))
        await using (var cmd = new NpgsqlCommand(
            """
            SELECT idempotency_key FROM booking_requests
            WHERE status = 'pending' AND (lease_until IS NULL OR lease_until < now())
            ORDER BY updated_at
            LIMIT @n
            """, conn))
        {
            cmd.Parameters.AddWithValue("n", batchSize);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                keys.Add(reader.GetString(0));
        }

        foreach (var key in keys)
        {
            ct.ThrowIfCancellationRequested();

            var row = await TryTakeLeaseAsync(key, ct);
            if (row is null)
                continue;

            var result = await ResumeAsync(row, ct);
            log.LogInformation("Resumed booking {BookingId}: HTTP {StatusCode}", row.BookingId, result.StatusCode);
        }
    }

    /// <summary>
    /// Returns either a final answer (Early), or a row this caller now holds the lease on (Row).
    /// </summary>
    private async Task<(ApiResult? Early, BookingRow? Row)> ClaimAsync(
        string eventId, string key, string customerId, CancellationToken ct)
    {
        await using var conn = await db.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        await LockKeyAsync(conn, tx, key, ct);

        var existing = await FindByKeyAsync(conn, tx, key, ct);
        if (existing is not null)
        {
            if (existing.EventId != eventId || existing.CustomerId != customerId)
                return (new ApiResult(400, new { error = "idempotency_key_mismatch" }), null);

            if (existing.Status != BookingStatus.Pending)
                return (ForStatus(existing), null);

            if (existing.LeaseActive)
                return (new ApiResult(503, new { error = "request_in_progress" }), null);

            await TakeLeaseAsync(conn, tx, key, ct);
            await tx.CommitAsync(ct);
            return (null, existing);
        }

        var ev = await LockEventAsync(conn, tx, eventId, ct);
        if (ev is null)
            return (new ApiResult(404, new { error = "event_not_found" }), null);

        var held = await CountHeldSeatsAsync(conn, tx, eventId, ct);
        var status = held < ev.Value.Capacity ? BookingStatus.Pending : BookingStatus.SoldOut;
        var row = new BookingRow(
            IdempotencyKey: key,
            BookingId: Guid.NewGuid().ToString("N"),
            EventId: eventId,
            CustomerId: customerId,
            AmountCents: ev.Value.PriceCents,
            Status: status,
            ChargeAttempt: 1,
            LeaseActive: status == BookingStatus.Pending);

        await InsertAsync(conn, tx, row, ct);
        await tx.CommitAsync(ct);

        if (status == BookingStatus.Pending)
            return (null, row);

        return (ForStatus(row), null);
    }

    /// <summary>
    /// Drives a pending booking to confirmed, declined, or still pending (retry later).
    /// Caller must hold the lease. The lease is always released on return or failure.
    /// </summary>
    private async Task<ApiResult> ResumeAsync(BookingRow row, CancellationToken ct)
    {
        try
        {
            var chargeId = await FindSucceededChargeIdAsync(row.BookingId, ct);

            if (chargeId is null)
            {
                var attempt = await payments.CreateChargeAsync(
                    row.CustomerId,
                    row.AmountCents,
                    row.BookingId,
                    $"{row.BookingId}:{row.ChargeAttempt}",
                    ct);

                if (attempt.Status == ChargeStatus.Declined)
                {
                    await SetDeclinedAsync(row.BookingId, ct);
                    return ForStatus(row with { Status = BookingStatus.Declined });
                }

                if (attempt.Status == ChargeStatus.ServerError)
                {
                    // The provider saved this 500 under the current key, so the next attempt needs a new key.
                    // Nothing was charged under this key. A charge from it would have been found above.
                    await ReleaseLeaseAsync(row.BookingId, bumpAttempt: true, ct);
                    return ForStatus(row);
                }

                if (attempt.Status == ChargeStatus.KeyInUse)
                {
                    await ReleaseLeaseAsync(row.BookingId, bumpAttempt: false, ct);
                    return new ApiResult(503, new { error = "request_in_progress" });
                }

                chargeId = attempt.ChargeId
                    ?? throw new InvalidOperationException("Provider reported success without a chargeId.");
            }

            await SetConfirmedAsync(row.BookingId, chargeId, ct);
            return ForStatus(row with { Status = BookingStatus.Confirmed });
        }
        catch (Exception ex)
        {
            // Outcome unknown (timeout, DB error, bad response). Release the lease so that a retry or the
            // reconciler can resume with the same key. A charge that did happen is found by the lookup.
            log.LogError(ex, "Booking {BookingId} is not complete; it will be resumed", row.BookingId);
            await TryReleaseLeaseAsync(row.BookingId);
            return ForStatus(row);
        }
    }

    private async Task<string?> FindSucceededChargeIdAsync(string bookingId, CancellationToken ct)
    {
        var charges = await payments.FindChargesByReferenceAsync(bookingId, ct);
        return charges.FirstOrDefault(c => c.Status == "succeeded")?.ChargeId;
    }

    private async Task<BookingRow?> TryTakeLeaseAsync(string key, CancellationToken ct)
    {
        await using var conn = await db.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        await LockKeyAsync(conn, tx, key, ct);
        var row = await FindByKeyAsync(conn, tx, key, ct);
        if (row is null || row.Status != BookingStatus.Pending || row.LeaseActive)
            return null;

        await TakeLeaseAsync(conn, tx, key, ct);
        await tx.CommitAsync(ct);
        return row;
    }

    private async Task TryReleaseLeaseAsync(string bookingId)
    {
        try
        {
            await ReleaseLeaseAsync(bookingId, bumpAttempt: false, CancellationToken.None);
        }
        catch (Exception ex)
        {
            // The lease expires on its own after 60 seconds.
            log.LogWarning(ex, "Could not release lease for booking {BookingId}", bookingId);
        }
    }

    private static ApiResult ForStatus(BookingRow row) => row.Status switch
    {
        BookingStatus.Confirmed => new ApiResult(201, new
        {
            bookingId = row.BookingId,
            eventId = row.EventId,
            customerId = row.CustomerId,
            status = "confirmed",
        }),
        BookingStatus.Declined => new ApiResult(402, new { error = "payment_declined" }),
        BookingStatus.SoldOut => new ApiResult(409, new { error = "sold_out" }),
        _ => new ApiResult(503, new { error = "booking_not_completed" }),
    };

    // ---- database helpers ----

    private static async Task LockKeyAsync(NpgsqlConnection conn, NpgsqlTransaction tx, string key, CancellationToken ct)
    {
        // Serialises all requests that use the same Idempotency-Key, across instances.
        await using var cmd = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtextextended(@k, 0))", conn, tx);
        cmd.Parameters.AddWithValue("k", key);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task<(int Capacity, long PriceCents)?> LockEventAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, string eventId, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand(
            "SELECT capacity, price_cents FROM events WHERE event_id = @e FOR UPDATE", conn, tx);
        cmd.Parameters.AddWithValue("e", eventId);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
            return null;

        return (reader.GetInt32(0), reader.GetInt64(1));
    }

    private static async Task<int> CountHeldSeatsAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, string eventId, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand(
            "SELECT count(*)::int FROM booking_requests WHERE event_id = @e AND status IN ('pending', 'confirmed')",
            conn, tx);
        cmd.Parameters.AddWithValue("e", eventId);
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct));
    }

    private static async Task<BookingRow?> FindByKeyAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, string key, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand(
            """
            SELECT idempotency_key, booking_id, event_id, customer_id, amount_cents, status, charge_attempt,
                   COALESCE(lease_until > now(), false)
            FROM booking_requests
            WHERE idempotency_key = @k
            FOR UPDATE
            """, conn, tx);
        cmd.Parameters.AddWithValue("k", key);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
            return null;

        return new BookingRow(
            IdempotencyKey: reader.GetString(0),
            BookingId: reader.GetString(1),
            EventId: reader.GetString(2),
            CustomerId: reader.GetString(3),
            AmountCents: reader.GetInt64(4),
            Status: reader.GetString(5),
            ChargeAttempt: reader.GetInt32(6),
            LeaseActive: reader.GetBoolean(7));
    }

    private static async Task InsertAsync(NpgsqlConnection conn, NpgsqlTransaction tx, BookingRow row, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand(
            """
            INSERT INTO booking_requests
                (idempotency_key, booking_id, event_id, customer_id, amount_cents, status, charge_attempt, lease_until)
            VALUES
                (@k, @b, @e, @c, @amount, @status, 1,
                 CASE WHEN @status = 'pending' THEN now() + interval '60 seconds' END)
            """, conn, tx);
        cmd.Parameters.AddWithValue("k", row.IdempotencyKey);
        cmd.Parameters.AddWithValue("b", row.BookingId);
        cmd.Parameters.AddWithValue("e", row.EventId);
        cmd.Parameters.AddWithValue("c", row.CustomerId);
        cmd.Parameters.AddWithValue("amount", row.AmountCents);
        cmd.Parameters.AddWithValue("status", row.Status);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task TakeLeaseAsync(NpgsqlConnection conn, NpgsqlTransaction tx, string key, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand(
            "UPDATE booking_requests SET lease_until = now() + interval '60 seconds', updated_at = now() WHERE idempotency_key = @k",
            conn, tx);
        cmd.Parameters.AddWithValue("k", key);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private async Task ReleaseLeaseAsync(string bookingId, bool bumpAttempt, CancellationToken ct)
    {
        await ExecuteAsync(
            """
            UPDATE booking_requests
            SET lease_until = NULL, charge_attempt = charge_attempt + @bump, updated_at = now()
            WHERE booking_id = @b AND status = 'pending'
            """,
            ct,
            ("bump", bumpAttempt ? 1 : 0),
            ("b", bookingId));
    }

    private async Task SetConfirmedAsync(string bookingId, string chargeId, CancellationToken ct)
    {
        await ExecuteAsync(
            """
            UPDATE booking_requests
            SET status = 'confirmed', charge_id = @c, lease_until = NULL, updated_at = now()
            WHERE booking_id = @b AND status = 'pending'
            """,
            ct,
            ("c", chargeId),
            ("b", bookingId));
    }

    private async Task SetDeclinedAsync(string bookingId, CancellationToken ct)
    {
        await ExecuteAsync(
            """
            UPDATE booking_requests
            SET status = 'declined', lease_until = NULL, updated_at = now()
            WHERE booking_id = @b AND status = 'pending'
            """,
            ct,
            ("b", bookingId));
    }

    private async Task ExecuteAsync(string sql, CancellationToken ct, params (string Name, object Value)[] args)
    {
        await using var conn = await db.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var (name, value) in args)
            cmd.Parameters.AddWithValue(name, value);
        await cmd.ExecuteNonQueryAsync(ct);
    }
}

public static class BookingStatus
{
    public const string Pending = "pending";
    public const string Confirmed = "confirmed";
    public const string Declined = "declined";
    public const string SoldOut = "sold_out";
}

public sealed record BookingRow(
    string IdempotencyKey,
    string BookingId,
    string EventId,
    string CustomerId,
    long AmountCents,
    string Status,
    int ChargeAttempt,
    bool LeaseActive);
