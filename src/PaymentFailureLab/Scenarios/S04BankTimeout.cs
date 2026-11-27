using PaymentFailureLab.Bank;
using PaymentFailureLab.Infrastructure;

namespace PaymentFailureLab.Scenarios;

/// <summary>
/// Scenario 4: the bank call times out. Half of the timeouts happen after the
/// bank already took the money, and from the outside the two cases look the same.
/// </summary>
internal sealed class S04BankTimeout : IScenario
{
    public const int Orders = 1_000;
    public const double TimeoutBeforeCharge = 0.05;
    public const double TimeoutAfterCharge = 0.05;
    private const int MaxAttempts = 3;
    private const long Amount = 25_000;

    private const string Schema = """
        CREATE TABLE payments (
            id             bigserial PRIMARY KEY,
            order_id       text   NOT NULL,
            amount         bigint NOT NULL,
            status         text   NOT NULL,
            bank_reference text,
            bank_charge_id text
        );
        """;

    public string Id => "04-bank-timeout";

    public string Title => "Bank call times out, sometimes after taking the money";

    public async Task<IReadOnlyList<VariantResult>> RunAsync(LabContext context, int seed, CancellationToken ct) =>
    [
        await RunDayAsync(context, seed, isProtected: false, (db, bank, token) => MeasureAsync(db, bank, "mark-failed-and-retry", false, token), ct),
        await RunDayAsync(context, seed, isProtected: true, (db, bank, token) => MeasureAsync(db, bank, "reference-and-status-query", true, token), ct),
    ];

    /// <summary>
    /// Runs one day of orders through the chosen pipeline and lets the caller
    /// inspect the resulting database and bank state before they are discarded.
    /// </summary>
    public static async Task<T> RunDayAsync<T>(
        LabContext context,
        int seed,
        bool isProtected,
        Func<LabDatabase, SimulatedBank, CancellationToken, Task<T>> inspect,
        CancellationToken ct)
    {
        await using var db = await LabDatabase.CreateAsync(context.ConnectionString, Schema, ct);
        var bank = new SimulatedBank(new FaultPlan(seed), TimeoutBeforeCharge, TimeoutAfterCharge);

        // Orders run one after another so that a seed reproduces the run exactly.
        for (var order = 0; order < Orders; order++)
        {
            var orderId = $"order-{order}";
            if (isProtected)
            {
                await PayWithReferenceAsync(db, bank, orderId, ct);
            }
            else
            {
                await PayAndRetryAsync(db, bank, orderId, ct);
            }
        }

        return await inspect(db, bank, ct);
    }

    /// <summary>
    /// Timeout is treated as "failed". The customer sees an error and taps pay
    /// again, which creates a new payment and a new bank charge.
    /// </summary>
    private static async Task PayAndRetryAsync(LabDatabase db, SimulatedBank bank, string orderId, CancellationToken ct)
    {
        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            var paymentId = await db.ScalarAsync<long>(
                "INSERT INTO payments (order_id, amount, status) VALUES ($1, $2, 'pending') RETURNING id", ct, orderId, Amount);
            try
            {
                var charge = await bank.ChargeAsync(orderId, Amount, reference: null, ct);
                await db.ExecuteAsync("UPDATE payments SET status = 'captured', bank_charge_id = $2 WHERE id = $1", ct, paymentId, charge.ChargeId);
                return;
            }
            catch (BankTimeoutException)
            {
                await db.ExecuteAsync("UPDATE payments SET status = 'failed' WHERE id = $1", ct, paymentId);
            }
        }
    }

    /// <summary>
    /// The payment gets one reference that is sent with every attempt. A timeout
    /// moves the payment to "unknown", and the bank is asked what happened
    /// before anything is retried. A retry reuses the reference, so the bank
    /// executes it at most once.
    /// </summary>
    private static async Task PayWithReferenceAsync(LabDatabase db, SimulatedBank bank, string orderId, CancellationToken ct)
    {
        var paymentId = await db.ScalarAsync<long>(
            "INSERT INTO payments (order_id, amount, status) VALUES ($1, $2, 'pending') RETURNING id", ct, orderId, Amount);
        var reference = $"pay-{paymentId}";
        await db.ExecuteAsync("UPDATE payments SET bank_reference = $2 WHERE id = $1", ct, paymentId, reference);

        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            BankCharge? charge;
            try
            {
                charge = await bank.ChargeAsync(orderId, Amount, reference, ct);
            }
            catch (BankTimeoutException)
            {
                await db.ExecuteAsync("UPDATE payments SET status = 'unknown' WHERE id = $1", ct, paymentId);
                charge = bank.FindByReference(reference);
            }

            if (charge is not null)
            {
                await db.ExecuteAsync("UPDATE payments SET status = 'captured', bank_charge_id = $2 WHERE id = $1", ct, paymentId, charge.ChargeId);
                return;
            }
        }

        // Every attempt timed out before reaching the bank: nothing was charged.
        await db.ExecuteAsync("UPDATE payments SET status = 'failed' WHERE id = $1", ct, paymentId);
    }

    private static async Task<VariantResult> MeasureAsync(LabDatabase db, SimulatedBank bank, string variant, bool isProtected, CancellationToken ct)
    {
        var capturedOrders = new HashSet<string>(StringComparer.Ordinal);
        await using (var command = db.DataSource.CreateCommand("SELECT order_id FROM payments WHERE status = 'captured'"))
        await using (var reader = await command.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                capturedOrders.Add(reader.GetString(0));
            }
        }

        var chargesPerOrder = bank.Charges.GroupBy(c => c.OrderId).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        var chargedMoreThanOnce = chargesPerOrder.Count(kv => kv.Value > 1);
        var extraCharges = chargesPerOrder.Sum(kv => Math.Max(0, kv.Value - 1));
        var chargedButShownFailed = chargesPerOrder.Keys.Count(order => !capturedOrders.Contains(order));
        var timeouts = await db.ScalarAsync<long>("SELECT count(*) FROM payments WHERE status IN ('failed', 'unknown')", ct);

        return new VariantResult(
            variant,
            isProtected,
            Orders,
            chargedMoreThanOnce + chargedButShownFailed,
            (extraCharges + chargedButShownFailed) * Amount,
            new Dictionary<string, long>
            {
                ["bank_charges"] = bank.Charges.Count,
                ["orders_charged_more_than_once"] = chargedMoreThanOnce,
                ["extra_charges"] = extraCharges,
                ["charged_but_order_failed"] = chargedButShownFailed,
                ["orders_captured"] = capturedOrders.Count,
                ["payments_failed_or_unknown"] = timeouts,
            });
    }
}
