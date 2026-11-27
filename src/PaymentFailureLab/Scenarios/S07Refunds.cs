using Npgsql;
using PaymentFailureLab.Infrastructure;

namespace PaymentFailureLab.Scenarios;

/// <summary>
/// Scenario 7: refunds race each other. A captured payment of 10,00 TL receives
/// 20 concurrent partial refunds of 1,00 TL (support agent clicking twice, an
/// automated rule and a human at the same time). At most 10 may succeed.
/// </summary>
internal sealed class S07Refunds : IScenario
{
    private const int PaymentCount = 20;
    private const int RefundsPerPayment = 20;
    private const long Captured = 1_000;
    private const long RefundAmount = 100;

    private const string Schema = """
        CREATE TABLE payments (
            id       bigint PRIMARY KEY,
            amount   bigint NOT NULL,
            refunded bigint NOT NULL DEFAULT 0
        );
        CREATE TABLE refunds (
            id         bigserial PRIMARY KEY,
            payment_id bigint NOT NULL REFERENCES payments (id),
            amount     bigint NOT NULL
        );
        """;

    private delegate Task RefundAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long paymentId, CancellationToken ct);

    public string Id => "07-refunds";

    public string Title => "20 concurrent partial refunds on one payment";

    public async Task<IReadOnlyList<VariantResult>> RunAsync(LabContext context, int seed, CancellationToken ct) =>
    [
        await MeasureAsync(context, "sum-then-insert", false, SumThenInsertAsync, ct),
        await MeasureAsync(context, "locked-running-total", true, LockedRunningTotalAsync, ct),
    ];

    private static async Task<VariantResult> MeasureAsync(LabContext context, string variant, bool isProtected, RefundAsync refund, CancellationToken ct)
    {
        await using var db = await LabDatabase.CreateAsync(context.ConnectionString, Schema, ct);
        await db.ExecuteAsync("INSERT INTO payments (id, amount) SELECT g, $1 FROM generate_series(1, $2) g", ct, Captured, PaymentCount);

        var requests = Enumerable.Range(1, PaymentCount)
            .SelectMany(payment => Enumerable.Repeat((long)payment, RefundsPerPayment))
            .Select(async paymentId =>
            {
                await using var connection = await db.DataSource.OpenConnectionAsync(ct);
                await using var transaction = await connection.BeginTransactionAsync(ct);
                await refund(connection, transaction, paymentId, ct);
                await transaction.CommitAsync(ct);
            });
        await Task.WhenAll(requests);

        var overRefunded = await db.ScalarAsync<long>(
            "SELECT count(*) FROM (SELECT payment_id FROM refunds GROUP BY payment_id HAVING sum(amount) > $1) o", ct, Captured);
        var excess = await db.ScalarAsync<long>(
            "SELECT coalesce(sum(total - $1), 0) FROM (SELECT sum(amount) AS total FROM refunds GROUP BY payment_id) t WHERE total > $1", ct, Captured);
        var refunds = await db.ScalarAsync<long>("SELECT count(*) FROM refunds", ct);

        return new VariantResult(
            variant,
            isProtected,
            PaymentCount * RefundsPerPayment,
            (int)overRefunded,
            excess,
            new Dictionary<string, long>
            {
                ["refunds_allowed"] = PaymentCount * (Captured / RefundAmount),
                ["refunds_made"] = refunds,
                ["payments_over_refunded"] = overRefunded,
                ["refunded_beyond_captured"] = excess,
            });
    }

    /// <summary>Adds up previous refunds, compares in code, inserts. Concurrent requests all see the same sum.</summary>
    private static async Task SumThenInsertAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long paymentId, CancellationToken ct)
    {
        var already = await connection.ScalarAsync<long>(transaction, "SELECT coalesce(sum(amount), 0)::bigint FROM refunds WHERE payment_id = $1", ct, paymentId);
        if (already + RefundAmount > Captured)
        {
            return;
        }

        await connection.ExecAsync(transaction, "INSERT INTO refunds (payment_id, amount) VALUES ($1, $2)", ct, paymentId, RefundAmount);
    }

    /// <summary>
    /// The payment row holds the running total and is locked while the refund is
    /// decided, so refunds of one payment are processed one at a time.
    /// </summary>
    private static async Task LockedRunningTotalAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long paymentId, CancellationToken ct)
    {
        var refunded = await connection.ScalarAsync<long>(transaction, "SELECT refunded FROM payments WHERE id = $1 FOR UPDATE", ct, paymentId);
        if (refunded + RefundAmount > Captured)
        {
            return;
        }

        await connection.ExecAsync(transaction, "UPDATE payments SET refunded = refunded + $2 WHERE id = $1", ct, paymentId, RefundAmount);
        await connection.ExecAsync(transaction, "INSERT INTO refunds (payment_id, amount) VALUES ($1, $2)", ct, paymentId, RefundAmount);
    }
}
