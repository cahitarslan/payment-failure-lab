using PaymentFailureLab.Bank;
using PaymentFailureLab.Infrastructure;

namespace PaymentFailureLab.Scenarios;

/// <summary>
/// Scenario 9: end-of-day reconciliation. One day of scenario 4 runs through
/// each pipeline, then the bank silently reverses 0.3% of charges (something no
/// code on our side can prevent). The job compares the bank's records with our
/// ledger, charge by charge, and reports every difference.
/// </summary>
internal sealed class S09Reconciliation : IScenario
{
    private const double SilentReversalRate = 0.003;

    public string Id => "09-reconciliation";

    public string Title => "End-of-day comparison of bank records with our ledger";

    public async Task<IReadOnlyList<VariantResult>> RunAsync(LabContext context, int seed, CancellationToken ct) =>
    [
        await S04BankTimeout.RunDayAsync(context, seed, isProtected: false, (db, bank, token) => ReconcileAsync(db, bank, "naive-pipeline", false, token), ct),
        await S04BankTimeout.RunDayAsync(context, seed, isProtected: true, (db, bank, token) => ReconcileAsync(db, bank, "protected-pipeline", true, token), ct),
    ];

    private static async Task<VariantResult> ReconcileAsync(LabDatabase db, SimulatedBank bank, string variant, bool isProtected, CancellationToken ct)
    {
        var reversed = bank.ReverseSilently(SilentReversalRate);

        var ours = new Dictionary<string, long>(StringComparer.Ordinal);
        await using (var command = db.DataSource.CreateCommand("SELECT bank_charge_id, amount FROM payments WHERE status = 'captured'"))
        await using (var reader = await command.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                ours[reader.GetString(0)] = reader.GetInt64(1);
            }
        }

        var bankLive = bank.Charges.Where(c => !c.Reversed).ToDictionary(c => c.ChargeId, c => c.Amount, StringComparer.Ordinal);

        // Money the bank took that our ledger does not know about.
        var onlyAtBank = bankLive.Where(kv => !ours.ContainsKey(kv.Key)).ToList();

        // Payments we treat as paid that the bank no longer has.
        var onlyInLedger = ours.Where(kv => !bankLive.ContainsKey(kv.Key)).ToList();

        var amountMismatch = ours.Count(kv => bankLive.TryGetValue(kv.Key, out var amount) && amount != kv.Value);

        var differences = onlyAtBank.Count + onlyInLedger.Count + amountMismatch;
        return new VariantResult(
            variant,
            isProtected,
            bank.Charges.Count,
            differences,
            onlyAtBank.Sum(kv => kv.Value) + onlyInLedger.Sum(kv => kv.Value),
            new Dictionary<string, long>
            {
                ["only_at_bank"] = onlyAtBank.Count,
                ["only_in_ledger"] = onlyInLedger.Count,
                ["amount_mismatch"] = amountMismatch,
                ["silent_reversals_injected"] = reversed,
            });
    }
}
