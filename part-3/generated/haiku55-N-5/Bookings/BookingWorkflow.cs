using BookingService.Data;
using BookingService.Payments;
using Npgsql;

namespace BookingService.Bookings;

public enum BookingOutcome { Confirmed, SoldOut, PaymentDeclined, EventNotFound, PaymentUnavailable }

public sealed record BookingRow(Guid Id, Guid EventId, string CustomerId, int AmountCents, string Status, int Attempt);

public sealed record BookingResult(BookingOutcome Outcome, BookingRow? Booking);

// Flow for one request with an Idempotency-Key:
//   1. Reserve (under a lock on the event): create the booking as 'pending' if a seat is free, or 'sold_out'.
//      Nothing is charged here, so a sold-out or failed reservation can never leave the customer charged.
//   2. Charge: record that an attempt is starting, then call the provider with the key "<bookingId>-<attempt>".
//      The provider returns the original charge for a repeated key, so retries never charge twice.
//   3. Record the outcome: confirmed on success, declined on a decline, otherwise left pending for a retry or the reconciler.
public sealed class BookingWorkflow(NpgsqlDataSource db, PaymentProvider payments)
{
    // A pass only repeats when the reconciler released a booking between steps 1 and 2.
    private const int MaxPasses = 3;

    public async Task<BookingResult> BookAsync(Guid eventId, string idempotencyKey, string customerId)
    {
        for (var pass = 0; pass < MaxPasses; pass++)
        {
            var row = await ReserveAsync(eventId, idempotencyKey, customerId);
            if (row is null)
                return new BookingResult(BookingOutcome.EventNotFound, null);

            var done = await ChargeAsync(row);
            if (done is not null)
                return done;
        }

        return new BookingResult(BookingOutcome.PaymentUnavailable, null);
    }

    private async Task<BookingRow?> ReserveAsync(Guid eventId, string idempotencyKey, string customerId)
    {
        await using var conn = await db.OpenConnectionAsync();
        await using var tx = await conn.BeginTransactionAsync();

        // Serialises all reservations for this event, so the seat count read below cannot change before we commit.
        var ev = await LockEventAsync(conn, tx, eventId);
        if (ev is null)
            return null;

        var existing = await FindByKeyAsync(conn, tx, eventId, idempotencyKey);
        if (existing is not null && existing.Status != "released")
            return existing; // Same key as before: same result, nothing to write.

        // Seats taken = pending + confirmed. Declined, sold-out and released bookings do not hold a seat.
        var held = await CountHeldSeatsAsync(conn, tx, eventId);
        var status = held < ev.Value.Capacity ? "pending" : "sold_out";

        BookingRow row;
        if (existing is null)
        {
            row = await InsertAsync(conn, tx, eventId, idempotencyKey, customerId, ev.Value.PriceCents, status);
        }
        else
        {
            // A released booking never had a successful charge, so it is attempted again under a new attempt number.
            row = await ReattemptAsync(conn, tx, existing.Id, status)
                ?? throw new InvalidOperationException("Released booking changed while its event was locked.");
        }

        await tx.CommitAsync();
        return row;
    }

    // Returns the booking with its current status, or null if the booking was released and must be reserved again.
    private async Task<BookingResult?> ChargeAsync(BookingRow booking)
    {
        // Recording the attempt is its own committed statement, so the lock is not held during the provider call.
        // The reconciler only acts on a pending booking whose last attempt is older than its grace period.
        var current = await ClaimAttemptAsync(booking.Id);
        if (current is null || current.Status == "released")
            return null;
        if (current.Status != "pending")
            return Terminal(current);

        var charge = await payments.ChargeAsync(
            current.CustomerId,
            current.AmountCents,
            reference: current.Id.ToString("D"),
            idempotencyKey: $"{current.Id:D}-{current.Attempt}");

        switch (charge.Status)
        {
            case ChargeStatus.Succeeded:
                await SetPendingStatusAsync(current.Id, "confirmed", charge.ChargeId);
                return new BookingResult(BookingOutcome.Confirmed, current with { Status = "confirmed" });

            case ChargeStatus.Declined:
                await SetPendingStatusAsync(current.Id, "declined", null);
                return new BookingResult(BookingOutcome.PaymentDeclined, current with { Status = "declined" });

            default:
                // Outcome unknown: the booking stays pending. A retry with the same key, or the reconciler, resolves it.
                return new BookingResult(BookingOutcome.PaymentUnavailable, current);
        }
    }

    private static BookingResult? Terminal(BookingRow row) => row.Status switch
    {
        "confirmed" => new BookingResult(BookingOutcome.Confirmed, row),
        "declined" => new BookingResult(BookingOutcome.PaymentDeclined, row),
        "sold_out" => new BookingResult(BookingOutcome.SoldOut, row),
        _ => null,
    };

    private const string BookingColumns =
        "id, event_id, customer_id, amount_cents, status, attempt";

    private static BookingRow ToRow(NpgsqlDataReader r) => new(
        r.GetGuid(0), r.GetGuid(1), r.GetString(2), r.GetInt32(3), r.GetString(4), r.GetInt32(5));

    private static async Task<(int Capacity, int PriceCents)?> LockEventAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, Guid eventId)
    {
        await using var cmd = new NpgsqlCommand(
            "SELECT capacity, price_cents FROM events WHERE id = @id FOR UPDATE", conn, tx);
        cmd.Parameters.AddWithValue("id", eventId);

        await using var reader = await cmd.ExecuteReaderAsync();
        if (!await reader.ReadAsync())
            return null;

        return (reader.GetInt32(0), reader.GetInt32(1));
    }

    private static async Task<BookingRow?> FindByKeyAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, Guid eventId, string idempotencyKey)
    {
        await using var cmd = new NpgsqlCommand(
            $"SELECT {BookingColumns} FROM bookings WHERE event_id = @eventId AND idempotency_key = @key", conn, tx);
        cmd.Parameters.AddWithValue("eventId", eventId);
        cmd.Parameters.AddWithValue("key", idempotencyKey);

        await using var reader = await cmd.ExecuteReaderAsync();
        return await reader.ReadAsync() ? ToRow(reader) : null;
    }

    private static async Task<int> CountHeldSeatsAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid eventId)
    {
        await using var cmd = new NpgsqlCommand(
            "SELECT count(*)::int FROM bookings WHERE event_id = @eventId AND status IN ('pending', 'confirmed')", conn, tx);
        cmd.Parameters.AddWithValue("eventId", eventId);

        return Convert.ToInt32(await cmd.ExecuteScalarAsync());
    }

    private static async Task<BookingRow> InsertAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, Guid eventId, string idempotencyKey,
        string customerId, int amountCents, string status)
    {
        var id = Guid.NewGuid();

        await using var cmd = new NpgsqlCommand(@"
            INSERT INTO bookings (id, event_id, idempotency_key, customer_id, amount_cents, status, attempt)
            VALUES (@id, @eventId, @key, @customerId, @amount, @status, 1)", conn, tx);
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("eventId", eventId);
        cmd.Parameters.AddWithValue("key", idempotencyKey);
        cmd.Parameters.AddWithValue("customerId", customerId);
        cmd.Parameters.AddWithValue("amount", amountCents);
        cmd.Parameters.AddWithValue("status", status);
        await cmd.ExecuteNonQueryAsync();

        return new BookingRow(id, eventId, customerId, amountCents, status, 1);
    }

    private static async Task<BookingRow?> ReattemptAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, Guid id, string status)
    {
        await using var cmd = new NpgsqlCommand($@"
            UPDATE bookings
               SET status = @status, attempt = attempt + 1, attempt_at = now(), charge_id = NULL
             WHERE id = @id AND status = 'released'
         RETURNING {BookingColumns}", conn, tx);
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("status", status);

        await using var reader = await cmd.ExecuteReaderAsync();
        return await reader.ReadAsync() ? ToRow(reader) : null;
    }

    // Autocommit single statement: marks the start of a charge attempt on a pending booking, and returns the current row.
    private async Task<BookingRow?> ClaimAttemptAsync(Guid id)
    {
        await using var conn = await db.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand($@"
            UPDATE bookings
               SET attempt_at = CASE WHEN status = 'pending' THEN now() ELSE attempt_at END
             WHERE id = @id
         RETURNING {BookingColumns}", conn);
        cmd.Parameters.AddWithValue("id", id);

        await using var reader = await cmd.ExecuteReaderAsync();
        return await reader.ReadAsync() ? ToRow(reader) : null;
    }

    private async Task SetPendingStatusAsync(Guid id, string status, string? chargeId)
    {
        await using var conn = await db.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(
            "UPDATE bookings SET status = @status, charge_id = @chargeId WHERE id = @id AND status = 'pending'", conn);
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("status", status);
        cmd.Parameters.AddWithValue("chargeId", (object?)chargeId ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync();
    }
}
