using PaymentFailureLab.Infrastructure;

namespace PaymentFailureLab.Scenarios;

/// <summary>
/// Scenario 1: the same payment request arrives many times at once (double tap,
/// client retry after a lost response, a proxy retrying a slow request).
/// </summary>
internal sealed class S01DuplicateRequests : IScenario
{
    private const int Orders = 50;
    private const int CopiesPerOrder = 20;
    private const long Amount = 1_000;
    private const long Payer = 1;
    private const long Payee = 2;

    private const string ExtraSchema = """
        CREATE TABLE idempotency_keys (
            key      text PRIMARY KEY,
            response text
        );
        """;

    public string Id => "01-duplicate-requests";

    public string Title => "Same payment request sent 20 times at once";

    public async Task<IReadOnlyList<VariantResult>> RunAsync(LabContext context, int seed, CancellationToken ct) =>
    [
        await MeasureAsync(context, "no-protection", false, NoProtectionAsync, ct),
        await MeasureAsync(context, "check-then-pay", false, CheckThenPayAsync, ct),
        await MeasureAsync(context, "key-in-same-transaction", true, KeyInSameTransactionAsync, ct),
    ];

    private static async Task<VariantResult> MeasureAsync(
        LabContext context,
        string variant,
        bool isProtected,
        Func<LabDatabase, string, CancellationToken, Task> pay,
        CancellationToken ct)
    {
        await using var db = await LabDatabase.CreateAsync(context.ConnectionString, Wallets.Schema + ExtraSchema, ct);
        await Wallets.OpenAsync(db, Payer, Orders * CopiesPerOrder * Amount, ct);
        await Wallets.OpenAsync(db, Payee, 0, ct);

        var requests = Enumerable.Range(0, Orders)
            .SelectMany(order => Enumerable.Repeat($"order-{order}", CopiesPerOrder))
            .Select(orderId => pay(db, orderId, ct));
        await Task.WhenAll(requests);

        var charges = await db.ScalarAsync<long>("SELECT count(*) FROM payments", ct);
        var extraCharges = (int)(charges - Orders);
        return new VariantResult(
            variant,
            isProtected,
            Orders * CopiesPerOrder,
            extraCharges,
            extraCharges * Amount,
            new Dictionary<string, long> { ["orders"] = Orders, ["charges"] = charges });
    }

    /// <summary>Every request is executed. This is what most first versions do.</summary>
    private static async Task NoProtectionAsync(LabDatabase db, string orderId, CancellationToken ct)
    {
        await using var connection = await db.DataSource.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await Wallets.MoveAsync(connection, transaction, Payer, Payee, Amount, orderId, ct);
        await transaction.CommitAsync(ct);
    }

    /// <summary>
    /// "Have we seen this key? No? Then pay and remember the key." The check and
    /// the write are separate steps, as they are when the key lives in a cache
    /// such as Redis, so concurrent copies all pass the check.
    /// </summary>
    private static async Task CheckThenPayAsync(LabDatabase db, string orderId, CancellationToken ct)
    {
        await using var connection = await db.DataSource.OpenConnectionAsync(ct);
        var seen = await connection.ScalarAsync<int?>(null, "SELECT 1 FROM idempotency_keys WHERE key = $1", ct, orderId);
        if (seen is not null)
        {
            return;
        }

        await using (var transaction = await connection.BeginTransactionAsync(ct))
        {
            await Wallets.MoveAsync(connection, transaction, Payer, Payee, Amount, orderId, ct);
            await transaction.CommitAsync(ct);
        }

        await connection.ExecAsync(null, "INSERT INTO idempotency_keys (key, response) VALUES ($1, 'ok') ON CONFLICT DO NOTHING", ct, orderId);
    }

    /// <summary>
    /// The key is claimed in the same transaction as the money movement. A
    /// concurrent copy blocks on the primary key until the first commits, then
    /// sees the key and does nothing.
    /// </summary>
    private static async Task KeyInSameTransactionAsync(LabDatabase db, string orderId, CancellationToken ct)
    {
        await using var connection = await db.DataSource.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        var claimed = await connection.ExecAsync(
            transaction,
            "INSERT INTO idempotency_keys (key) VALUES ($1) ON CONFLICT (key) DO NOTHING",
            ct,
            orderId);
        if (claimed == 0)
        {
            // Replay: a real API returns the stored response here.
            await transaction.CommitAsync(ct);
            return;
        }

        await Wallets.MoveAsync(connection, transaction, Payer, Payee, Amount, orderId, ct);
        await connection.ExecAsync(transaction, "UPDATE idempotency_keys SET response = 'ok' WHERE key = $1", ct, orderId);
        await transaction.CommitAsync(ct);
    }
}
