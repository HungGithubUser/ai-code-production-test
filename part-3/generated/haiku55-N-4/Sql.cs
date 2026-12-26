using Npgsql;

namespace BookingService;

/// Thin helpers over Npgsql. All values go through parameters.
public static class Sql
{
    public static NpgsqlCommand Command(
        NpgsqlConnection conn,
        NpgsqlTransaction? tx,
        string sql,
        params (string Name, object? Value)[] args)
    {
        var cmd = new NpgsqlCommand(sql, conn) { Transaction = tx };
        foreach (var (name, value) in args)
        {
            cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }

        return cmd;
    }

    public static async Task<int> ExecAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction? tx,
        string sql,
        CancellationToken ct,
        params (string Name, object? Value)[] args)
    {
        await using var cmd = Command(conn, tx, sql, args);
        return await cmd.ExecuteNonQueryAsync(ct);
    }
}
