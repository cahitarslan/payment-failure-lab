using Npgsql;

namespace PaymentFailureLab.Infrastructure;

/// <summary>
/// Thin helpers over Npgsql. Positional parameters ($1, $2, ...) keep the SQL in
/// the scenarios readable and every value parameterized.
/// </summary>
internal static class Sql
{
    public static async Task<int> ExecAsync(this NpgsqlConnection connection, NpgsqlTransaction? transaction, string sql, CancellationToken ct, params object[] args)
    {
        await using var command = Build(connection, transaction, sql, args);
        return await command.ExecuteNonQueryAsync(ct);
    }

    public static async Task<T?> ScalarAsync<T>(this NpgsqlConnection connection, NpgsqlTransaction? transaction, string sql, CancellationToken ct, params object[] args)
    {
        await using var command = Build(connection, transaction, sql, args);
        var value = await command.ExecuteScalarAsync(ct);
        return value is null or DBNull ? default : (T)value;
    }

    /// <summary>True when PostgreSQL chose this transaction as a deadlock victim.</summary>
    public static bool IsDeadlock(this Exception exception) =>
        exception is PostgresException { SqlState: PostgresErrorCodes.DeadlockDetected };

    private static NpgsqlCommand Build(NpgsqlConnection connection, NpgsqlTransaction? transaction, string sql, object[] args)
    {
        var command = new NpgsqlCommand(sql, connection, transaction);
        foreach (var arg in args)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = arg });
        }

        return command;
    }
}
