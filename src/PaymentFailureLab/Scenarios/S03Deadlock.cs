using System.Diagnostics;
using Npgsql;
using PaymentFailureLab.Infrastructure;

namespace PaymentFailureLab.Scenarios;

/// <summary>
/// Scenario 3: two wallets pay each other at the same time. A-to-B locks A then
/// B, B-to-A locks B then A, and each waits for the other forever. PostgreSQL
/// detects the cycle after deadlock_timeout (1 s by default) and kills one of
/// them, so the customer sees an error.
/// </summary>
internal sealed class S03Deadlock : IScenario
{
    private const int Pairs = 10;
    private const int TransfersPerPair = 40;
    private const long StartBalance = 100_000;
    private const long Amount = 10;

    private delegate Task LockAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long payer, long payee, CancellationToken ct);

    public string Id => "03-deadlock";

    public string Title => "Opposite transfers between the same two wallets";

    public async Task<IReadOnlyList<VariantResult>> RunAsync(LabContext context, int seed, CancellationToken ct) =>
    [
        await MeasureAsync(context, "lock-payer-first", false, LockPayerFirstAsync, ct),
        await MeasureAsync(context, "lock-in-id-order", true, LockInIdOrderAsync, ct),
    ];

    private static async Task<VariantResult> MeasureAsync(LabContext context, string variant, bool isProtected, LockAsync lockAccounts, CancellationToken ct)
    {
        await using var db = await LabDatabase.CreateAsync(context.ConnectionString, Wallets.Schema, ct);
        for (long wallet = 1; wallet <= Pairs * 2; wallet++)
        {
            await Wallets.OpenAsync(db, wallet, StartBalance, ct);
        }

        var deadlocks = 0;
        var stopwatch = Stopwatch.StartNew();
        var requests = Enumerable.Range(0, Pairs).SelectMany(pair => Enumerable.Range(0, TransfersPerPair).Select(async i =>
        {
            long a = (pair * 2) + 1, b = (pair * 2) + 2;
            var (payer, payee) = i % 2 == 0 ? (a, b) : (b, a);
            try
            {
                await using var connection = await db.DataSource.OpenConnectionAsync(ct);
                await using var transaction = await connection.BeginTransactionAsync(ct);
                await lockAccounts(connection, transaction, payer, payee, ct);
                await Wallets.MoveAsync(connection, transaction, payer, payee, Amount, $"t-{pair}-{i}", ct);
                await transaction.CommitAsync(ct);
            }
            catch (Exception ex) when (ex.IsDeadlock())
            {
                Interlocked.Increment(ref deadlocks);
            }
        }));
        await Task.WhenAll(requests);
        stopwatch.Stop();

        var total = await db.ScalarAsync<long>("SELECT sum(balance) FROM accounts", ct);
        return new VariantResult(
            variant,
            isProtected,
            Pairs * TransfersPerPair,
            deadlocks,
            Math.Abs(total - (Pairs * 2 * StartBalance)),
            new Dictionary<string, long>
            {
                ["deadlocks"] = deadlocks,
                ["succeeded"] = (Pairs * TransfersPerPair) - deadlocks,
                ["elapsed_ms"] = stopwatch.ElapsedMilliseconds,
            });
    }

    /// <summary>The natural first version: lock the payer, then the payee.</summary>
    private static async Task LockPayerFirstAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long payer, long payee, CancellationToken ct)
    {
        await connection.ExecAsync(transaction, "SELECT 1 FROM accounts WHERE id = $1 FOR UPDATE", ct, payer);
        await connection.ExecAsync(transaction, "SELECT 1 FROM accounts WHERE id = $1 FOR UPDATE", ct, payee);
    }

    /// <summary>Both rows in one statement, always in id order, so every transfer queues the same way.</summary>
    private static Task LockInIdOrderAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long payer, long payee, CancellationToken ct) =>
        connection.ExecAsync(transaction, "SELECT 1 FROM accounts WHERE id = ANY($1) ORDER BY id FOR UPDATE", ct, new[] { payer, payee });
}
