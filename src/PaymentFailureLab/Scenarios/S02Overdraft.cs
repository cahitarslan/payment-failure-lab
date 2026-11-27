using Npgsql;
using PaymentFailureLab.Infrastructure;

namespace PaymentFailureLab.Scenarios;

/// <summary>
/// Scenario 2: many payments race for one balance. Each wallet holds 10,00 TL and
/// receives 30 concurrent payments of 1,00 TL, so exactly 10 may succeed.
/// </summary>
internal sealed class S02Overdraft : IScenario
{
    private const int WalletCount = 20;
    private const int PaymentsPerWallet = 30;
    private const long StartBalance = 1_000;
    private const long Amount = 100;
    private const long Merchant = 0;

    private delegate Task PayAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long payer, CancellationToken ct);

    public string Id => "02-overdraft";

    public string Title => "30 concurrent payments against a balance that covers 10";

    public async Task<IReadOnlyList<VariantResult>> RunAsync(LabContext context, int seed, CancellationToken ct) =>
    [
        await MeasureAsync(context, "read-then-write", false, ReadThenWriteAsync, ct),
        await MeasureAsync(context, "check-then-decrement", false, CheckThenDecrementAsync, ct),
        await MeasureAsync(context, "row-lock", true, RowLockAsync, ct),
        await MeasureAsync(context, "conditional-update", true, ConditionalUpdateAsync, ct),
    ];

    private static async Task<VariantResult> MeasureAsync(LabContext context, string variant, bool isProtected, PayAsync pay, CancellationToken ct)
    {
        await using var db = await LabDatabase.CreateAsync(context.ConnectionString, Wallets.Schema, ct);
        await Wallets.OpenAsync(db, Merchant, 0, ct);
        for (long wallet = 1; wallet <= WalletCount; wallet++)
        {
            await Wallets.OpenAsync(db, wallet, StartBalance, ct);
        }

        var requests = Enumerable.Range(1, WalletCount)
            .SelectMany(wallet => Enumerable.Repeat((long)wallet, PaymentsPerWallet))
            .Select(async payer =>
            {
                await using var connection = await db.DataSource.OpenConnectionAsync(ct);
                await using var transaction = await connection.BeginTransactionAsync(ct);
                await pay(connection, transaction, payer, ct);
                await transaction.CommitAsync(ct);
            });
        await Task.WhenAll(requests);

        var captured = await db.ScalarAsync<long>("SELECT count(*) FROM payments WHERE status = 'captured'", ct);
        var negativeWallets = await db.ScalarAsync<long>("SELECT count(*) FROM accounts WHERE id <> 0 AND balance < 0", ct);
        var walletTotal = await db.ScalarAsync<long>("SELECT sum(balance) FROM accounts WHERE id <> 0", ct);
        var merchant = await Wallets.BalanceAsync(db, Merchant, ct);

        const long allowed = WalletCount * (StartBalance / Amount);
        var moneyBefore = WalletCount * StartBalance;
        var moneyAfter = walletTotal + merchant;

        // Wrong money = money created out of thin air plus money spent that did not exist.
        var created = Math.Abs(moneyAfter - moneyBefore);
        var overdrawn = await db.ScalarAsync<long>("SELECT coalesce(sum(-balance), 0) FROM accounts WHERE id <> 0 AND balance < 0", ct);

        return new VariantResult(
            variant,
            isProtected,
            WalletCount * PaymentsPerWallet,
            (int)Math.Max(0, captured - allowed),
            created + overdrawn,
            new Dictionary<string, long>
            {
                ["allowed"] = allowed,
                ["captured"] = captured,
                ["negative_wallets"] = negativeWallets,
                ["money_created"] = moneyAfter - moneyBefore,
                ["overdrawn"] = overdrawn,
                ["merchant_received"] = merchant,
            });
    }

    /// <summary>Reads the balance, decides in code, writes back the computed value.</summary>
    private static async Task ReadThenWriteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long payer, CancellationToken ct)
    {
        var balance = await connection.ScalarAsync<long>(transaction, "SELECT balance FROM accounts WHERE id = $1", ct, payer);
        if (balance < Amount)
        {
            await RecordAsync(connection, transaction, payer, "declined", ct);
            return;
        }

        await connection.ExecAsync(transaction, "UPDATE accounts SET balance = $2 WHERE id = $1", ct, payer, balance - Amount);
        await connection.ExecAsync(transaction, "UPDATE accounts SET balance = balance + $2 WHERE id = $1", ct, Merchant, Amount);
        await RecordAsync(connection, transaction, payer, "captured", ct);
    }

    /// <summary>Reads the balance to decide, then decrements relatively. No lost update, but the check is stale.</summary>
    private static async Task CheckThenDecrementAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long payer, CancellationToken ct)
    {
        var balance = await connection.ScalarAsync<long>(transaction, "SELECT balance FROM accounts WHERE id = $1", ct, payer);
        if (balance < Amount)
        {
            await RecordAsync(connection, transaction, payer, "declined", ct);
            return;
        }

        await connection.ExecAsync(transaction, "UPDATE accounts SET balance = balance - $2 WHERE id = $1", ct, payer, Amount);
        await connection.ExecAsync(transaction, "UPDATE accounts SET balance = balance + $2 WHERE id = $1", ct, Merchant, Amount);
        await RecordAsync(connection, transaction, payer, "captured", ct);
    }

    /// <summary>SELECT ... FOR UPDATE: the second payment waits and then sees the new balance.</summary>
    private static async Task RowLockAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long payer, CancellationToken ct)
    {
        var balance = await connection.ScalarAsync<long>(transaction, "SELECT balance FROM accounts WHERE id = $1 FOR UPDATE", ct, payer);
        if (balance < Amount)
        {
            await RecordAsync(connection, transaction, payer, "declined", ct);
            return;
        }

        await connection.ExecAsync(transaction, "UPDATE accounts SET balance = balance - $2 WHERE id = $1", ct, payer, Amount);
        await connection.ExecAsync(transaction, "UPDATE accounts SET balance = balance + $2 WHERE id = $1", ct, Merchant, Amount);
        await RecordAsync(connection, transaction, payer, "captured", ct);
    }

    /// <summary>The check and the write are one statement; the database decides atomically.</summary>
    private static async Task ConditionalUpdateAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long payer, CancellationToken ct)
    {
        var debited = await connection.ExecAsync(
            transaction,
            "UPDATE accounts SET balance = balance - $2 WHERE id = $1 AND balance >= $2",
            ct,
            payer,
            Amount);
        if (debited == 0)
        {
            await RecordAsync(connection, transaction, payer, "declined", ct);
            return;
        }

        await connection.ExecAsync(transaction, "UPDATE accounts SET balance = balance + $2 WHERE id = $1", ct, Merchant, Amount);
        await RecordAsync(connection, transaction, payer, "captured", ct);
    }

    private static Task<int> RecordAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long payer, string status, CancellationToken ct) =>
        connection.ExecAsync(
            transaction,
            "INSERT INTO payments (order_id, payer_id, payee_id, amount, status) VALUES ($1, $2, $3, $4, $5)",
            ct,
            Guid.NewGuid().ToString("N"),
            payer,
            Merchant,
            Amount,
            status);
}
