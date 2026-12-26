using Npgsql;

public enum BookingOutcome
{
    Confirmed,
    SoldOut,
    PaymentDeclined,
    EventNotFound,
    KeyReused,
    NotCompleted,
}

public sealed record BookingResult(
    BookingOutcome Outcome,
    Guid BookingId = default,
    Guid EventId = default,
    string CustomerId = "");

/// <summary>
/// Books a seat and charges for it.
///
/// booking_requests row states:
///   pending           seat held, payment not settled yet (the client may retry)
///   confirmed         seat held and charged (final)
///   payment_declined  no seat, no money (final)
///   sold_out          no seat was free (final)
///
/// Capacity: pending and confirmed rows both count against capacity. A seat is
/// claimed under a row lock on the event, so the count is exact across instances.
/// Confirmed bookings therefore never exceed capacity.
///
/// Payment: the provider key is "{bookingId}-{attempt}" and the reference is bookingId.
/// The provider saves each answer per key, so repeating a key never charges again.
/// The provider also saves 500 answers. Repeating a key that got a 500 only repeats
/// the 500, so before moving to the next attempt number we check the provider for a
/// succeeded charge with this reference.
/// </summary>
public sealed class BookingWorkflow
{
    private readonly NpgsqlDataSource _db;
    private readonly PaymentClient _payments;
    private readonly ILogger<BookingWorkflow> _logger;

    public BookingWorkflow(NpgsqlDataSource db, PaymentClient payments, ILogger<BookingWorkflow> logger)
    {
        _db = db;
        _payments = payments;
        _logger = logger;
    }

    public async Task<BookingResult> BookAsync(Guid eventId, string customerId, string idempotencyKey)
    {
        var claim = await ClaimSeatAsync(eventId, customerId, idempotencyKey);
        if (claim.Final is not null)
        {
            return claim.Final;
        }
        return await CompletePaymentAsync(claim.Pending!);
    }

    private async Task<Claim> ClaimSeatAsync(Guid eventId, string customerId, string idempotencyKey)
    {
        await using var conn = await _db.OpenConnectionAsync();
        await using var tx = await conn.BeginTransactionAsync();

        // Lock the event row. All claims for this event wait here, so the seat count
        // below cannot change before this transaction commits.
        int capacity;
        int priceCents;
        await using (var eventCmd = new NpgsqlCommand(
            "SELECT capacity, price_cents FROM events WHERE id = @id FOR UPDATE", conn, tx))
        {
            eventCmd.Parameters.AddWithValue("id", eventId);
            await using var reader = await eventCmd.ExecuteReaderAsync();
            if (!await reader.ReadAsync())
            {
                return new Claim(new BookingResult(BookingOutcome.EventNotFound), null);
            }
            capacity = reader.GetInt32(0);
            priceCents = reader.GetInt32(1);
        }

        var existing = await FindRequestAsync(conn, tx, eventId, idempotencyKey);
        if (existing is not null)
        {
            await tx.CommitAsync();
            return ReplayClaim(existing, eventId, customerId);
        }

        var seatsTaken = await CountSeatsAsync(conn, tx, eventId);
        var bookingId = Guid.NewGuid();

        if (seatsTaken >= capacity)
        {
            await InsertRequestAsync(conn, tx, bookingId, eventId, idempotencyKey, customerId, priceCents, "sold_out");
            await tx.CommitAsync();
            return new Claim(new BookingResult(BookingOutcome.SoldOut, bookingId, eventId, customerId), null);
        }

        await InsertRequestAsync(conn, tx, bookingId, eventId, idempotencyKey, customerId, priceCents, "pending");
        await tx.CommitAsync();
        return new Claim(null, new PendingBooking(bookingId, eventId, customerId, priceCents, 0));
    }

    private static Claim ReplayClaim(StoredRequest stored, Guid eventId, string customerId)
    {
        if (stored.CustomerId != customerId)
        {
            return new Claim(new BookingResult(BookingOutcome.KeyReused), null);
        }

        return stored.Status switch
        {
            "pending" => new Claim(null, new PendingBooking(
                stored.Id, eventId, customerId, stored.AmountCents, stored.ProviderAttempt)),
            "confirmed" => new Claim(new BookingResult(BookingOutcome.Confirmed, stored.Id, eventId, customerId), null),
            "payment_declined" => new Claim(new BookingResult(BookingOutcome.PaymentDeclined, stored.Id, eventId, customerId), null),
            "sold_out" => new Claim(new BookingResult(BookingOutcome.SoldOut, stored.Id, eventId, customerId), null),
            _ => throw new InvalidOperationException($"Unknown booking status '{stored.Status}'."),
        };
    }

    private async Task<BookingResult> CompletePaymentAsync(PendingBooking booking)
    {
        var key = $"{booking.BookingId}-{booking.ProviderAttempt}";
        var attempt = await _payments.ChargeAsync(
            key, booking.CustomerId, booking.AmountCents, booking.BookingId.ToString());

        switch (attempt.Outcome)
        {
            case ChargeOutcome.Succeeded:
                return await ConfirmAsync(booking, attempt.ChargeId!);

            case ChargeOutcome.Declined:
                await SetPendingStatusAsync(booking.BookingId, "payment_declined");
                return Result(BookingOutcome.PaymentDeclined, booking);

            case ChargeOutcome.ProviderError:
                return await MoveToNextAttemptAsync(booking);

            default:
                // InFlight or Unknown: the provider may still be charging this key.
                // Leave the row pending; the client retries with the same key.
                _logger.LogWarning(
                    "Payment outcome unknown for booking {BookingId} (attempt {Attempt}): {Outcome}",
                    booking.BookingId, booking.ProviderAttempt, attempt.Outcome);
                return Result(BookingOutcome.NotCompleted, booking);
        }
    }

    private async Task<BookingResult> MoveToNextAttemptAsync(PendingBooking booking)
    {
        // The provider finished this key with a saved 500, so repeating it would only
        // repeat the 500. Before a new key is used, check that no charge for this
        // booking has succeeded under an earlier key.
        string? chargeId;
        try
        {
            chargeId = await _payments.FindSucceededChargeIdAsync(booking.BookingId.ToString());
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException)
        {
            _logger.LogWarning(ex, "Could not check charges for booking {BookingId}", booking.BookingId);
            return Result(BookingOutcome.NotCompleted, booking);
        }

        if (chargeId is not null)
        {
            return await ConfirmAsync(booking, chargeId);
        }

        // Only one instance can move the attempt number forward.
        await using (var conn = await _db.OpenConnectionAsync())
        await using (var cmd = new NpgsqlCommand(
            "UPDATE booking_requests SET provider_attempt = provider_attempt + 1 " +
            "WHERE id = @id AND provider_attempt = @attempt AND status = 'pending'", conn))
        {
            cmd.Parameters.AddWithValue("id", booking.BookingId);
            cmd.Parameters.AddWithValue("attempt", booking.ProviderAttempt);
            await cmd.ExecuteNonQueryAsync();
        }

        // The client's retry will pay with the new key.
        return Result(BookingOutcome.NotCompleted, booking);
    }

    private async Task<BookingResult> ConfirmAsync(PendingBooking booking, string chargeId)
    {
        await using var conn = await _db.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(
            "UPDATE booking_requests SET status = 'confirmed', charge_id = @chargeId " +
            "WHERE id = @id AND status IN ('pending', 'confirmed')", conn);
        cmd.Parameters.AddWithValue("chargeId", chargeId);
        cmd.Parameters.AddWithValue("id", booking.BookingId);
        await cmd.ExecuteNonQueryAsync();

        return Result(BookingOutcome.Confirmed, booking);
    }

    private async Task SetPendingStatusAsync(Guid bookingId, string status)
    {
        await using var conn = await _db.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(
            "UPDATE booking_requests SET status = @status WHERE id = @id AND status = 'pending'", conn);
        cmd.Parameters.AddWithValue("status", status);
        cmd.Parameters.AddWithValue("id", bookingId);
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<StoredRequest?> FindRequestAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, Guid eventId, string idempotencyKey)
    {
        await using var cmd = new NpgsqlCommand(
            "SELECT id, customer_id, amount_cents, status, provider_attempt " +
            "FROM booking_requests WHERE event_id = @eventId AND idempotency_key = @key", conn, tx);
        cmd.Parameters.AddWithValue("eventId", eventId);
        cmd.Parameters.AddWithValue("key", idempotencyKey);

        await using var reader = await cmd.ExecuteReaderAsync();
        if (!await reader.ReadAsync())
        {
            return null;
        }
        return new StoredRequest(
            reader.GetGuid(0),
            reader.GetString(1),
            reader.GetInt32(2),
            reader.GetString(3),
            reader.GetInt32(4));
    }

    private static async Task<int> CountSeatsAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid eventId)
    {
        await using var cmd = new NpgsqlCommand(
            "SELECT COUNT(*)::int FROM booking_requests " +
            "WHERE event_id = @eventId AND status IN ('pending', 'confirmed')", conn, tx);
        cmd.Parameters.AddWithValue("eventId", eventId);
        return Convert.ToInt32(await cmd.ExecuteScalarAsync());
    }

    private static async Task InsertRequestAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, Guid id, Guid eventId,
        string idempotencyKey, string customerId, int amountCents, string status)
    {
        await using var cmd = new NpgsqlCommand(
            "INSERT INTO booking_requests (id, event_id, idempotency_key, customer_id, amount_cents, status) " +
            "VALUES (@id, @eventId, @key, @customerId, @amount, @status)", conn, tx);
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("eventId", eventId);
        cmd.Parameters.AddWithValue("key", idempotencyKey);
        cmd.Parameters.AddWithValue("customerId", customerId);
        cmd.Parameters.AddWithValue("amount", amountCents);
        cmd.Parameters.AddWithValue("status", status);
        await cmd.ExecuteNonQueryAsync();
    }

    private static BookingResult Result(BookingOutcome outcome, PendingBooking booking) =>
        new(outcome, booking.BookingId, booking.EventId, booking.CustomerId);

    private sealed record PendingBooking(Guid BookingId, Guid EventId, string CustomerId, int AmountCents, int ProviderAttempt);

    private sealed record StoredRequest(Guid Id, string CustomerId, int AmountCents, string Status, int ProviderAttempt);

    private sealed record Claim(BookingResult? Final, PendingBooking? Pending);
}
