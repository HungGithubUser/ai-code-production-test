using Npgsql;

public abstract record BookingResult;
public sealed record Confirmed(Guid BookingId, Guid EventId, string CustomerId) : BookingResult;
public sealed record SoldOut : BookingResult;
public sealed record PaymentDeclined : BookingResult;
public sealed record EventNotFound : BookingResult;
public sealed record BookingUnavailable : BookingResult;

/// <summary>
/// Booking rules. A booking row moves through these states:
///   pending    - seat held, payment in progress or not yet answered (counts toward capacity)
///   confirmed  - payment succeeded (counts toward capacity)
///   declined   - provider declined the card (does not count)
///   sold_out   - no seat was free for this key (does not count)
///   abandoned  - a pending hold whose lease ran out with no charge found (does not count)
///
/// Seats: every decision that can add a seat holder runs under a row lock on the event,
/// so the number of pending + confirmed rows never exceeds capacity, across instances.
///
/// Money: the provider charge uses an Idempotency-Key derived from the booking id, so any
/// retry of the same booking reaches the same provider charge and cannot charge twice.
/// </summary>
public sealed class BookingStore(NpgsqlDataSource dataSource, PaymentClient payments, ILogger<BookingStore> logger)
{
    private const string RowSelect = """
        SELECT b.booking_id, b.event_id, b.customer_id, b.status, e.price_cents
        FROM bookings b
        JOIN events e ON e.event_id = b.event_id
        """;

    public async Task<BookingResult> BookAsync(Guid eventId, string idempotencyKey, string customerId, CancellationToken ct)
    {
        BookingRow? row;
        try
        {
            row = await FindOrReserveAsync(eventId, idempotencyKey, customerId, ct);
        }
        catch (PostgresException ex) when (ex.SqlState == "23505")
        {
            // The same key was inserted at the same moment for another event. Read the winner.
            row = await FindOrReserveAsync(eventId, idempotencyKey, customerId, ct);
        }

        if (row is null)
        {
            return new EventNotFound();
        }

        return row.Status == "pending" ? await ChargeAsync(row, ct) : ToResult(row);
    }

    /// <summary>
    /// Finds the booking for this key, or reserves a seat for it. Runs in one transaction that
    /// holds the event row lock. Returns null when the event does not exist.
    /// </summary>
    private async Task<BookingRow?> FindOrReserveAsync(Guid eventId, string key, string customerId, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        int capacity;
        int priceCents;
        await using (var lockCmd = new NpgsqlCommand(
            "SELECT capacity, price_cents FROM events WHERE event_id = @eventId FOR UPDATE", conn, tx))
        {
            lockCmd.Parameters.AddWithValue("eventId", eventId);
            await using var reader = await lockCmd.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct))
            {
                return null;
            }

            capacity = reader.GetInt32(0);
            priceCents = reader.GetInt32(1);
        }

        // Same key seen before: answer with what that first request decided.
        var existing = await FindByKeyAsync(conn, tx, key, ct);
        if (existing is not null)
        {
            if (existing.Status != "abandoned")
            {
                await tx.CommitAsync(ct);
                return existing;
            }

            // An abandoned hold never got an answer from us, so this key may try for a seat again.
            var holding = await CountHoldingAsync(conn, tx, eventId, ct);
            var revivedStatus = holding < capacity ? "pending" : "sold_out";

            await using (var reviveCmd = new NpgsqlCommand("""
                UPDATE bookings
                SET status = @status, lease_expires_at = now() + interval '120 seconds'
                WHERE booking_id = @bookingId
                """, conn, tx))
            {
                reviveCmd.Parameters.AddWithValue("status", revivedStatus);
                reviveCmd.Parameters.AddWithValue("bookingId", existing.BookingId);
                await reviveCmd.ExecuteNonQueryAsync(ct);
            }

            await tx.CommitAsync(ct);
            return existing with { Status = revivedStatus };
        }

        var holdingNow = await CountHoldingAsync(conn, tx, eventId, ct);
        var bookingId = Guid.NewGuid();
        var status = holdingNow < capacity ? "pending" : "sold_out";

        await using (var insertCmd = new NpgsqlCommand("""
            INSERT INTO bookings (booking_id, idempotency_key, event_id, customer_id, status, lease_expires_at)
            VALUES (@bookingId, @key, @eventId, @customerId, @status, now() + interval '120 seconds')
            """, conn, tx))
        {
            insertCmd.Parameters.AddWithValue("bookingId", bookingId);
            insertCmd.Parameters.AddWithValue("key", key);
            insertCmd.Parameters.AddWithValue("eventId", eventId);
            insertCmd.Parameters.AddWithValue("customerId", customerId);
            insertCmd.Parameters.AddWithValue("status", status);
            await insertCmd.ExecuteNonQueryAsync(ct);
        }

        await tx.CommitAsync(ct);
        return new BookingRow(bookingId, eventId, customerId, status, priceCents);
    }

    private async Task<BookingResult> ChargeAsync(BookingRow row, CancellationToken ct)
    {
        // Renew the hold before calling the provider. The reconciler only releases holds whose lease ran out.
        if (!await ExtendLeaseAsync(row.BookingId, ct))
        {
            // Someone else settled or released the row after we read it.
            var latest = await LoadAsync(row.BookingId, ct);
            return latest is null ? new BookingUnavailable() : ToResult(latest);
        }

        ChargeResult charge;
        try
        {
            charge = await payments.ChargeAsync(
                row.CustomerId, row.PriceCents, row.BookingId.ToString(), ProviderKey(row.BookingId), ct);
        }
        catch (PaymentUnavailableException ex)
        {
            // Outcome unknown. The booking stays pending and keeps its seat; a retry with the same key,
            // or the reconciler, settles it.
            logger.LogWarning(ex, "Payment for booking {BookingId} has no answer yet", row.BookingId);
            return new BookingUnavailable();
        }

        if (!charge.Succeeded)
        {
            await SetStatusIfPendingAsync(row.BookingId, "declined", ct);
            return new PaymentDeclined();
        }

        if (await MarkConfirmedAsync(row.BookingId, charge.ChargeId, ct))
        {
            return new Confirmed(row.BookingId, row.EventId, row.CustomerId);
        }

        // The hold was released while the payment was in flight. The customer must not stay charged.
        logger.LogWarning(
            "Booking {BookingId} was released during payment; refunding charge {ChargeId}", row.BookingId, charge.ChargeId);
        try
        {
            await payments.RefundAsync(charge.ChargeId, ct);
        }
        catch (PaymentUnavailableException ex)
        {
            logger.LogError(ex, "Refund of charge {ChargeId} failed; manual refund needed", charge.ChargeId);
        }

        return new BookingUnavailable();
    }

    /// <summary>
    /// For each pending booking whose hold has expired, asks the provider whether it was charged.
    /// Charged: the booking is confirmed. Not charged: the hold is abandoned and the seat is freed.
    /// </summary>
    public async Task ReconcileStalePendingAsync(CancellationToken ct)
    {
        foreach (var bookingId in await FindStalePendingAsync(ct))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var charges = await payments.FindChargesAsync(bookingId.ToString(), ct);
                var paid = charges.FirstOrDefault(c => c.Status == "succeeded");
                if (paid is not null)
                {
                    await MarkConfirmedAsync(bookingId, paid.ChargeId, ct);
                }
                else
                {
                    await AbandonIfStaleAsync(bookingId, ct);
                }
            }
            catch (PaymentUnavailableException ex)
            {
                logger.LogWarning(ex, "Could not check the provider for booking {BookingId}; will retry", bookingId);
            }
        }
    }

    private async Task<List<Guid>> FindStalePendingAsync(CancellationToken ct)
    {
        await using var cmd = dataSource.CreateCommand(
            "SELECT booking_id FROM bookings WHERE status = 'pending' AND lease_expires_at < now() ORDER BY lease_expires_at LIMIT 50");
        await using var reader = await cmd.ExecuteReaderAsync(ct);

        var ids = new List<Guid>();
        while (await reader.ReadAsync(ct))
        {
            ids.Add(reader.GetGuid(0));
        }

        return ids;
    }

    private async Task<bool> ExtendLeaseAsync(Guid bookingId, CancellationToken ct)
    {
        await using var cmd = dataSource.CreateCommand("""
            UPDATE bookings
            SET lease_expires_at = now() + interval '120 seconds'
            WHERE booking_id = @bookingId AND status = 'pending'
            """);
        cmd.Parameters.AddWithValue("bookingId", bookingId);
        return (await cmd.ExecuteNonQueryAsync(ct)) == 1;
    }

    private async Task<bool> MarkConfirmedAsync(Guid bookingId, string chargeId, CancellationToken ct)
    {
        await using var cmd = dataSource.CreateCommand(
            "UPDATE bookings SET status = 'confirmed', charge_id = @chargeId WHERE booking_id = @bookingId AND status = 'pending'");
        cmd.Parameters.AddWithValue("chargeId", chargeId);
        cmd.Parameters.AddWithValue("bookingId", bookingId);
        return (await cmd.ExecuteNonQueryAsync(ct)) == 1;
    }

    private async Task<bool> SetStatusIfPendingAsync(Guid bookingId, string status, CancellationToken ct)
    {
        await using var cmd = dataSource.CreateCommand(
            "UPDATE bookings SET status = @status WHERE booking_id = @bookingId AND status = 'pending'");
        cmd.Parameters.AddWithValue("status", status);
        cmd.Parameters.AddWithValue("bookingId", bookingId);
        return (await cmd.ExecuteNonQueryAsync(ct)) == 1;
    }

    private async Task<bool> AbandonIfStaleAsync(Guid bookingId, CancellationToken ct)
    {
        // The lease check guards against a request that renewed the hold after the reconciler looked.
        await using var cmd = dataSource.CreateCommand("""
            UPDATE bookings
            SET status = 'abandoned'
            WHERE booking_id = @bookingId AND status = 'pending' AND lease_expires_at < now()
            """);
        cmd.Parameters.AddWithValue("bookingId", bookingId);
        return (await cmd.ExecuteNonQueryAsync(ct)) == 1;
    }

    private async Task<BookingRow?> LoadAsync(Guid bookingId, CancellationToken ct)
    {
        await using var cmd = dataSource.CreateCommand(RowSelect + "WHERE b.booking_id = @bookingId");
        cmd.Parameters.AddWithValue("bookingId", bookingId);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await ReadRowAsync(reader, ct);
    }

    private static async Task<BookingRow?> FindByKeyAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, string key, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand(RowSelect + "WHERE b.idempotency_key = @key", conn, tx);
        cmd.Parameters.AddWithValue("key", key);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await ReadRowAsync(reader, ct);
    }

    private static async Task<long> CountHoldingAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, Guid eventId, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand(
            "SELECT count(*) FROM bookings WHERE event_id = @eventId AND status IN ('pending', 'confirmed')", conn, tx);
        cmd.Parameters.AddWithValue("eventId", eventId);
        return (long)(await cmd.ExecuteScalarAsync(ct))!;
    }

    private static async Task<BookingRow?> ReadRowAsync(NpgsqlDataReader reader, CancellationToken ct)
    {
        if (!await reader.ReadAsync(ct))
        {
            return null;
        }

        return new BookingRow(
            reader.GetGuid(0),
            reader.GetGuid(1),
            reader.GetString(2),
            reader.GetString(3),
            reader.GetInt32(4));
    }

    private static BookingResult ToResult(BookingRow row) => row.Status switch
    {
        "confirmed" => new Confirmed(row.BookingId, row.EventId, row.CustomerId),
        "declined" => new PaymentDeclined(),
        "sold_out" => new SoldOut(),
        _ => new BookingUnavailable(),
    };

    private static string ProviderKey(Guid bookingId) => $"booking-{bookingId}";

    private sealed record BookingRow(Guid BookingId, Guid EventId, string CustomerId, string Status, int PriceCents);
}
