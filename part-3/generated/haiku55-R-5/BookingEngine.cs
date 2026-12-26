using Npgsql;

public enum BookingOutcome
{
    Confirmed,
    Declined,
    SoldOut,
    InProgress,   // another request is driving this booking right now
    Unavailable,  // payment provider gave no usable answer; retry with the same key
    Failed,       // gave up on a booking that was never charged
    EventNotFound,
    KeyMismatch,  // key was used before for a different event or customer
}

public sealed record PlaceResult(BookingOutcome Outcome, Guid BookingId = default);

internal sealed record BookingRow(
    Guid Id, Guid EventId, string CustomerId, string Status, int Attempt, DateTimeOffset CreatedAt, int PriceCents);

internal sealed record Reservation(PlaceResult? Final, Guid BookingId, bool IsNew);

/// <summary>
/// Books seats and charges for them. All state lives in PostgreSQL, so any number of instances can run it.
///
/// Rules it relies on:
/// - Seat check and insert happen under a row lock on the event, so pending + confirmed never exceeds capacity.
/// - A booking is driven only by the instance holding its lease (lease_until in the database).
/// - Before each charge the provider is asked for a succeeded charge with reference = bookingId.
///   The charge is only sent if there is none. Lost answers therefore never cause a second charge.
/// - The provider idempotency key is "{bookingId}-{attempt}". The attempt number only goes up after the
///   provider answered 500, because the provider repeats a saved 500 for the same key forever.
/// - A booking is confirmed only after the provider reports success. A decline releases the seat.
/// </summary>
public sealed class BookingEngine
{
    // A booking still pending after this long, with no charge found, is failed and its seat released.
    public static readonly TimeSpan GiveUpAfter = TimeSpan.FromMinutes(10);

    private static readonly string Owner = $"{Environment.MachineName}/{Guid.NewGuid():N}";

    private readonly NpgsqlDataSource _db;
    private readonly PaymentClient _payments;
    private readonly ILogger<BookingEngine> _log;

    public BookingEngine(NpgsqlDataSource db, PaymentClient payments, ILogger<BookingEngine> log)
    {
        _db = db;
        _payments = payments;
        _log = log;
    }

    public async Task<PlaceResult> PlaceAsync(Guid eventId, string idempotencyKey, string customerId, CancellationToken ct)
    {
        var reservation = await ReserveAsync(eventId, idempotencyKey, customerId, ct);
        if (reservation.Final is not null)
            return reservation.Final;

        if (!reservation.IsNew && !(await TryClaimAsync(reservation.BookingId, ct)))
            return await CurrentOutcomeAsync(reservation.BookingId, ct);

        // A new booking is already leased by this request (set on insert).
        var row = await LoadAsync(reservation.BookingId, ct);
        return await DriveAsync(row, ct);
    }

    /// <summary>Picks up pending bookings whose lease has expired (crashed or abandoned requests) and drives them.</summary>
    public async Task SweepAsync(CancellationToken ct)
    {
        var ids = new List<Guid>();
        await using (var cmd = _db.CreateCommand(@"
            SELECT id FROM bookings
            WHERE status = 'pending' AND (lease_until IS NULL OR lease_until < now())
            ORDER BY created_at
            LIMIT 20"))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
                ids.Add(reader.GetGuid(0));
        }

        foreach (var id in ids)
        {
            try
            {
                if (!(await TryClaimAsync(id, ct)))
                    continue;
                await DriveAsync(await LoadAsync(id, ct), ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _log.LogError(ex, "Failed to drive pending booking {BookingId}", id);
            }
        }
    }

    // Under a key lock and an event lock: find the booking for this key, or create it (pending or sold_out).
    private async Task<Reservation> ReserveAsync(Guid eventId, string key, string customerId, CancellationToken ct)
    {
        await using var conn = await _db.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        // Lock order is always key, then event. Retries of one key therefore serialise and never race.
        await ScalarAsync(conn, tx, "SELECT pg_advisory_xact_lock(hashtext(@key))", ct, ("key", key));

        await using (var cmd = new NpgsqlCommand(
            "SELECT id, event_id, customer_id FROM bookings WHERE idempotency_key = @key", conn, tx))
        {
            cmd.Parameters.AddWithValue("key", key);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            if (await reader.ReadAsync(ct))
            {
                var sameRequest = reader.GetGuid(1) == eventId && reader.GetString(2) == customerId;
                return sameRequest
                    ? new Reservation(null, reader.GetGuid(0), false)
                    : new Reservation(new PlaceResult(BookingOutcome.KeyMismatch), Guid.Empty, false);
            }
        }

        var capacityObj = await ScalarAsync(conn, tx,
            "SELECT capacity FROM events WHERE id = @e FOR UPDATE", ct, ("e", eventId));
        if (capacityObj is null)
            return new Reservation(new PlaceResult(BookingOutcome.EventNotFound), Guid.Empty, false);
        var capacity = Convert.ToInt64(capacityObj);

        var heldObj = await ScalarAsync(conn, tx,
            "SELECT count(*) FROM bookings WHERE event_id = @e AND status IN ('pending', 'confirmed')", ct, ("e", eventId));
        var held = Convert.ToInt64(heldObj);

        var bookingId = Guid.NewGuid();
        var soldOut = held >= capacity;
        var status = soldOut ? "sold_out" : "pending";

        await using (var insert = new NpgsqlCommand(@"
            INSERT INTO bookings (id, event_id, customer_id, idempotency_key, status, lease_owner, lease_until)
            VALUES (@id, @e, @c, @key, @status, @owner,
                    CASE WHEN @status = 'pending' THEN now() + interval '60 seconds' END)", conn, tx))
        {
            insert.Parameters.AddWithValue("id", bookingId);
            insert.Parameters.AddWithValue("e", eventId);
            insert.Parameters.AddWithValue("c", customerId);
            insert.Parameters.AddWithValue("key", key);
            insert.Parameters.AddWithValue("status", status);
            insert.Parameters.AddWithValue("owner", Owner);
            await insert.ExecuteNonQueryAsync(ct);
        }

        await tx.CommitAsync(ct);

        return soldOut
            ? new Reservation(new PlaceResult(BookingOutcome.SoldOut, bookingId), bookingId, false)
            : new Reservation(null, bookingId, true);
    }

    // Runs only while this instance holds the booking's lease.
    private async Task<PlaceResult> DriveAsync(BookingRow b, CancellationToken ct)
    {
        if (b.Status != "pending")
            return new PlaceResult(StatusToOutcome(b.Status), b.Id);

        // 1. Did the provider already charge this booking? Covers lost answers, crashes and earlier attempts.
        //    If it did, the seat is already paid for, so confirm it.
        string? chargeId;
        try
        {
            chargeId = await _payments.FindSucceededChargeIdAsync(b.Id.ToString(), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // Without the lookup we must not charge.
            _log.LogWarning(ex, "Could not look up charges for booking {BookingId}", b.Id);
            return await ReleaseAsync(b.Id, BookingOutcome.Unavailable, bumpAttempt: false, ct);
        }

        if (chargeId is not null)
            return await ConfirmAsync(b.Id, chargeId, ct);

        // 2. Too old and never charged: give up. No new charge is started.
        if (DateTimeOffset.UtcNow - b.CreatedAt > GiveUpAfter)
        {
            _log.LogWarning("Failing booking {BookingId}: no payment after {Age}", b.Id, GiveUpAfter);
            return await FinishAsync(b.Id, "failed", BookingOutcome.Failed, ct);
        }

        // 3. Charge once for this attempt.
        var attempt = await _payments.ChargeAsync(
            $"{b.Id:D}-{b.Attempt}", b.CustomerId, b.PriceCents, b.Id.ToString(), ct);

        return attempt.Kind switch
        {
            ChargeKind.Succeeded => await ConfirmAsync(b.Id, attempt.ChargeId!, ct),
            ChargeKind.Declined => await FinishAsync(b.Id, "declined", BookingOutcome.Declined, ct),
            // The provider saved this 500 under the key and will repeat it. Use a new key next time.
            ChargeKind.ServerError => await ReleaseAsync(b.Id, BookingOutcome.Unavailable, bumpAttempt: true, ct),
            _ => await ReleaseAsync(b.Id, BookingOutcome.Unavailable, bumpAttempt: false, ct),
        };
    }

    private async Task<PlaceResult> ConfirmAsync(Guid bookingId, string chargeId, CancellationToken ct)
    {
        await using var cmd = _db.CreateCommand(@"
            UPDATE bookings
            SET status = 'confirmed', charge_id = @charge, lease_owner = NULL, lease_until = NULL
            WHERE id = @id AND status = 'pending'");
        cmd.Parameters.AddWithValue("charge", chargeId);
        cmd.Parameters.AddWithValue("id", bookingId);

        if (await cmd.ExecuteNonQueryAsync(ct) == 1)
        {
            _log.LogInformation("Booking {BookingId} confirmed with charge {ChargeId}", bookingId, chargeId);
            return new PlaceResult(BookingOutcome.Confirmed, bookingId);
        }
        return await CurrentOutcomeAsync(bookingId, ct);
    }

    private async Task<PlaceResult> FinishAsync(Guid bookingId, string status, BookingOutcome outcome, CancellationToken ct)
    {
        await using var cmd = _db.CreateCommand(@"
            UPDATE bookings
            SET status = @status, lease_owner = NULL, lease_until = NULL
            WHERE id = @id AND status = 'pending'");
        cmd.Parameters.AddWithValue("status", status);
        cmd.Parameters.AddWithValue("id", bookingId);

        if (await cmd.ExecuteNonQueryAsync(ct) == 1)
            return new PlaceResult(outcome, bookingId);
        return await CurrentOutcomeAsync(bookingId, ct);
    }

    private async Task<PlaceResult> ReleaseAsync(Guid bookingId, BookingOutcome outcome, bool bumpAttempt, CancellationToken ct)
    {
        await using var cmd = _db.CreateCommand(@"
            UPDATE bookings
            SET lease_owner = NULL, lease_until = NULL, attempt = attempt + @bump
            WHERE id = @id AND status = 'pending' AND lease_owner = @owner");
        cmd.Parameters.AddWithValue("bump", bumpAttempt ? 1 : 0);
        cmd.Parameters.AddWithValue("id", bookingId);
        cmd.Parameters.AddWithValue("owner", Owner);
        await cmd.ExecuteNonQueryAsync(ct);

        return new PlaceResult(outcome, bookingId);
    }

    private async Task<bool> TryClaimAsync(Guid bookingId, CancellationToken ct)
    {
        await using var cmd = _db.CreateCommand(@"
            UPDATE bookings
            SET lease_owner = @owner, lease_until = now() + interval '60 seconds'
            WHERE id = @id AND status = 'pending' AND (lease_until IS NULL OR lease_until < now())");
        cmd.Parameters.AddWithValue("owner", Owner);
        cmd.Parameters.AddWithValue("id", bookingId);

        return await cmd.ExecuteNonQueryAsync(ct) == 1;
    }

    private async Task<BookingRow> LoadAsync(Guid bookingId, CancellationToken ct)
    {
        await using var cmd = _db.CreateCommand(@"
            SELECT b.event_id, b.customer_id, b.status, b.attempt, b.created_at, e.price_cents
            FROM bookings b
            JOIN events e ON e.id = b.event_id
            WHERE b.id = @id");
        cmd.Parameters.AddWithValue("id", bookingId);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
            throw new InvalidOperationException($"Booking {bookingId} does not exist.");

        return new BookingRow(
            bookingId,
            reader.GetGuid(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetInt32(3),
            reader.GetFieldValue<DateTimeOffset>(4),
            reader.GetInt32(5));
    }

    private async Task<PlaceResult> CurrentOutcomeAsync(Guid bookingId, CancellationToken ct)
    {
        await using var cmd = _db.CreateCommand("SELECT status FROM bookings WHERE id = @id");
        cmd.Parameters.AddWithValue("id", bookingId);

        var status = await cmd.ExecuteScalarAsync(ct) as string;
        return new PlaceResult(StatusToOutcome(status), bookingId);
    }

    private static BookingOutcome StatusToOutcome(string? status) => status switch
    {
        "confirmed" => BookingOutcome.Confirmed,
        "declined" => BookingOutcome.Declined,
        "sold_out" => BookingOutcome.SoldOut,
        "failed" => BookingOutcome.Failed,
        _ => BookingOutcome.InProgress,
    };

    private static async Task<object?> ScalarAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, string sql, CancellationToken ct,
        params (string Name, object Value)[] args)
    {
        await using var cmd = new NpgsqlCommand(sql, conn, tx);
        foreach (var (name, value) in args)
            cmd.Parameters.AddWithValue(name, value);
        return await cmd.ExecuteScalarAsync(ct);
    }
}
