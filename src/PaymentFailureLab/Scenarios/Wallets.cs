using Npgsql;
using PaymentFailureLab.Infrastructure;

namespace PaymentFailureLab.Scenarios;

/// <summary>
/// The smallest wallet model the scenarios need: one balance column per account.
/// Amounts are integers in kuruş (1 TL = 100 kuruş).
/// </summary>
internal static class Wallets
{
    public const string Schema = """
        CREATE TABLE accounts (
            id      bigint PRIMARY KEY,
            balance bigint NOT NULL
        );
        CREATE TABLE payments (
            id         bigserial PRIMARY KEY,
            order_id   text   NOT NULL,
            payer_id   bigint NOT NULL,
            payee_id   bigint NOT NULL,
            amount     bigint NOT NULL,
            status     text   NOT NULL
        );
        """;

    public static Task OpenAsync(LabDatabase db, long id, long balance, CancellationToken ct) =>
        db.ExecuteAsync("INSERT INTO accounts (id, balance) VALUES ($1, $2)", ct, id, balance);

    public static Task<long> BalanceAsync(LabDatabase db, long id, CancellationToken ct) =>
        db.ScalarAsync<long>("SELECT balance FROM accounts WHERE id = $1", ct, id);

    /// <summary>Moves money with relative updates inside the caller's transaction.</summary>
    public static async Task MoveAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long payer, long payee, long amount, string orderId, CancellationToken ct)
    {
        await connection.ExecAsync(transaction, "UPDATE accounts SET balance = balance - $2 WHERE id = $1", ct, payer, amount);
        await connection.ExecAsync(transaction, "UPDATE accounts SET balance = balance + $2 WHERE id = $1", ct, payee, amount);
        await connection.ExecAsync(
            transaction,
            "INSERT INTO payments (order_id, payer_id, payee_id, amount, status) VALUES ($1, $2, $3, $4, 'captured')",
            ct,
            orderId,
            payer,
            payee,
            amount);
    }
}
