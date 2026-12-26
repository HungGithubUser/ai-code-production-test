using System.Text.Json;
using Npgsql;

namespace BookingService;

public enum BookingStatus
{
    Confirmed,
    SoldOut,
    Declined,
    EventNotFound,
    Incomplete,
}

public sealed record BookingResult(BookingStatus Status, string EventId, string CustomerId, string? BookingId);

public sealed record EventInfo(string EventId, string Name, int Capacity, int PriceCents);

public sealed record EventSummary(string EventId, string Name, int Capacity, int PriceCents, int SeatsBooked);

internal sealed record BookingRow(string Id, string EventId, string CustomerId, string Status, string? ChargeId);

/// Reserve a seat, charge once, confirm.
///
/// Invariant: pending + confirmed rows per event never exceed capacity. Reservations take the event row lock,
/// so this holds across both instances. A charge only happens after a hold is taken, and the hold is only
/// converted to confirmed, never added to.
///
/// The booking id is the provider's reference and Idempotency-Key. Any retry of the same charge returns the same
/// provider charge, so the customer is charged at most once per booking.
public sealed class BookingFlow(NpgsqlDataSource dataSource, PaymentProviderClient payments, ILogger<BookingFlow> log)
{
    public async Task<string> CreateEventAsync(string name, int capacity, int priceCents, CancellationToken ct)
    {
        var eventId = Guid.NewGuid().ToString("D");
        await RunAsync(
            "INSERT INTO events (id, name, capacity, price_cents) VALUES (@id, @name, @capacity, @price)",
            ct,
            ("id", eventId),
            ("name", name),
            ("capacity", capacity),
            ("price", priceCents));
        return eventId;
    }

    public async Task<EventSummary?> GetEventAsync(string eventId, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var cmd = Sql.Command(
            conn,
            null,
            @"SELECT e.name, e.capacity, e.price_cents,
                     (SELECT count(*) FROM bookings b WHERE b.event_id = e.id AND b.status = 'confirmed')
              FROM events e
              WHERE e.id = @id",
            ("id", eventId));

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
        {
            return null;
        }

        return new EventSummary(
            eventId,
            reader.GetString(0),
            reader.GetInt32(1),
            reader.GetInt32(2),
            (int)reader.GetInt64(3));
    }

    public async Task<BookingResult> PlaceBookingAsync(string eventId, string customerId, string idempotencyKey, CancellationToken ct)
    {
        BookingRow? row;
        try
        {
            row = await ReserveAsync(eventId, customerId, idempotencyKey, ct);
        }
        catch (PostgresException ex) when (ex.SqlState == "23505")
        {
            // The same key was written concurrently for another event. That row is committed now, so read it.
            row = await ReserveAsync(eventId, customerId, idempotencyKey, ct);
        }

        if (row is null)
        {
            return new BookingResult(BookingStatus.EventNotFound, eventId, customerId, null);
        }

        switch (row.Status)
        {
            case "confirmed":
                return Outcome(BookingStatus.Confirmed, row);
            case "sold_out":
                return Outcome(BookingStatus.SoldOut, row);
            case "declined":
                return Outcome(BookingStatus.Declined, row);
            case "pending":
                return await ChargeAsync(row, ct);
            default:
                // expired for another event, refund_pending, or refunded: the first attempt never finished.
                return Outcome(BookingStatus.Incomplete, row);
        }
    }

    private async Task<BookingRow?> ReserveAsync(string eventId, string customerId, string idempotencyKey, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        // Locking the event row serialises all reservations for this event, across both instances.
        var ev = await ReadEventAsync(conn, tx, eventId, forUpdate: true, ct);
        if (ev is null)
        {
            return null;
        }

        var existing = await FindByKeyAsync(conn, tx, idempotencyKey, ct);
        if (existing is not null && !(existing.Status == "expired" && existing.EventId == eventId))
        {
            // This key was seen before: its stored outcome is the answer.
            await tx.CommitAsync(ct);
            return existing;
        }

        var held = await CountHeldAsync(conn, tx, eventId, ct);
        var status = held < ev.Capacity ? "pending" : "sold_out";

        if (existing is not null)
        {
            // The earlier attempt released its hold without charging. Take the hold again on the same row,
            // so the provider idempotency key (the booking id) stays the same.
            await Sql.ExecAsync(
                conn,
                tx,
                "UPDATE bookings SET status = @status, updated_at = now() WHERE id = @id",
                ct,
                ("status", status),
                ("id", existing.Id));
            await tx.CommitAsync(ct);
            return existing with { Status = status };
        }

        var row = new BookingRow(Guid.NewGuid().ToString("D"), eventId, customerId, status, null);
        await Sql.ExecAsync(
            conn,
            tx,
            "INSERT INTO bookings (id, event_id, customer_id, idempotency_key, status) VALUES (@id, @event, @customer, @key, @status)",
            ct,
            ("id", row.Id),
            ("event", eventId),
            ("customer", customerId),
            ("key", idempotencyKey),
            ("status", status));
        await tx.CommitAsync(ct);
        return row;
    }

    private async Task<BookingResult> ChargeAsync(BookingRow row, CancellationToken ct)
    {
        var priceCents = await PriceOfAsync(row.EventId, ct);

        ChargeOutcome outcome;
        try
        {
            outcome = await payments.CreateChargeAsync(row.CustomerId, priceCents, row.Id, row.Id, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or PaymentProviderException or System.Text.Json.JsonException or OperationCanceledException)
        {
            // The outcome is unknown. The hold stays. A retry with the same key, or the reconciler, settles it.
            log.LogWarning(ex, "Charge for booking {BookingId} did not complete; booking stays pending", row.Id);
            return Outcome(BookingStatus.Incomplete, row);
        }

        if (outcome.Status == ChargeStatus.Declined)
        {
            // No charge exists, so the seat is free again.
            await RunAsync(
                "UPDATE bookings SET status = 'declined', updated_at = now() WHERE id = @id AND charge_id IS NULL AND status IN ('pending', 'expired')",
                ct,
                ("id", row.Id));
            return Outcome(BookingStatus.Declined, row);
        }

        var chargeId = outcome.ChargeId ?? throw new PaymentProviderException("Succeeded charge without an id.");
        return await RecordChargeAsync(row, chargeId, ct);
    }

    private async Task<BookingResult> RecordChargeAsync(BookingRow row, string chargeId, CancellationToken ct)
    {
        var confirmed = await RunAsync(
            "UPDATE bookings SET status = 'confirmed', charge_id = @charge, updated_at = now() WHERE id = @id AND status = 'pending'",
            ct,
            ("charge", chargeId),
            ("id", row.Id));
        if (confirmed == 1)
        {
            return Outcome(BookingStatus.Confirmed, row);
        }

        // The row is no longer pending. Either the reconciler already confirmed this same charge, or the hold
        // was released while the charge was in flight.
        var status = await ReadStatusAsync(row.Id, ct);
        if (status == "confirmed")
        {
            return Outcome(BookingStatus.Confirmed, row);
        }

        // Charged without a seat. Hand the charge to the reconciler, which refunds it.
        await RunAsync(
            "UPDATE bookings SET status = 'refund_pending', charge_id = @charge, updated_at = now() WHERE id = @id AND status IN ('expired', 'refund_pending')",
            ct,
            ("charge", chargeId),
            ("id", row.Id));
        log.LogWarning("Booking {BookingId} was charged after its hold was released; refund queued", row.Id);
        return Outcome(BookingStatus.Incomplete, row);
    }

    private async Task<int> PriceOfAsync(string eventId, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        var ev = await ReadEventAsync(conn, null, eventId, forUpdate: false, ct);
        return ev?.PriceCents ?? throw new InvalidOperationException($"Event {eventId} does not exist.");
    }

    private async Task<string?> ReadStatusAsync(string bookingId, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var cmd = Sql.Command(conn, null, "SELECT status FROM bookings WHERE id = @id", ("id", bookingId));
        return (string?)await cmd.ExecuteScalarAsync(ct);
    }

    private async Task<int> RunAsync(string sql, CancellationToken ct, params (string Name, object? Value)[] args)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        return await Sql.ExecAsync(conn, null, sql, ct, args);
    }

    private static BookingResult Outcome(BookingStatus status, BookingRow row) =>
        new(status, row.EventId, row.CustomerId, row.Id);

    private static async Task<EventInfo?> ReadEventAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction? tx,
        string eventId,
        bool forUpdate,
        CancellationToken ct)
    {
        var sql = forUpdate
            ? "SELECT name, capacity, price_cents FROM events WHERE id = @id FOR UPDATE"
            : "SELECT name, capacity, price_cents FROM events WHERE id = @id";

        await using var cmd = Sql.Command(conn, tx, sql, ("id", eventId));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
        {
            return null;
        }

        return new EventInfo(eventId, reader.GetString(0), reader.GetInt32(1), reader.GetInt32(2));
    }

    private static async Task<int> CountHeldAsync(NpgsqlConnection conn, NpgsqlTransaction tx, string eventId, CancellationToken ct)
    {
        await using var cmd = Sql.Command(
            conn,
            tx,
            "SELECT count(*) FROM bookings WHERE event_id = @event AND status IN ('pending', 'confirmed')",
            ("event", eventId));
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct));
    }

    private static async Task<BookingRow?> FindByKeyAsync(NpgsqlConnection conn, NpgsqlTransaction tx, string key, CancellationToken ct)
    {
        await using var cmd = Sql.Command(
            conn,
            tx,
            "SELECT id, event_id, customer_id, status, charge_id FROM bookings WHERE idempotency_key = @key",
            ("key", key));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
        {
            return null;
        }

        return new BookingRow(
            reader.GetString(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetString(3),
            reader.IsDBNull(4) ? null : reader.GetString(4));
    }
}
