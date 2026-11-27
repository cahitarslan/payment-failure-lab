namespace PaymentFailureLab.Scenarios;

/// <summary>One failure mode, measured once without protection and once (or more) with it.</summary>
internal interface IScenario
{
    /// <summary>Stable id used in results files, for example "01-retry".</summary>
    string Id { get; }

    string Title { get; }

    Task<IReadOnlyList<VariantResult>> RunAsync(LabContext context, int seed, CancellationToken ct);
}

internal sealed record LabContext(string ConnectionString);

/// <summary>
/// The outcome of one variant in one run.
/// </summary>
/// <param name="Variant">Short variant id, for example "naive" or "idempotency-key".</param>
/// <param name="Protected">Whether this variant applies the protective pattern.</param>
/// <param name="Requests">How many requests or operations the run sent.</param>
/// <param name="Incidents">How many of them ended in a wrong outcome (double charge, overdraft, lost message, ...).</param>
/// <param name="MoneyErrorMinor">Absolute amount of money, in kuruş, that ended up in the wrong place.</param>
/// <param name="Details">Scenario specific counters, reported as they are.</param>
internal sealed record VariantResult(
    string Variant,
    bool Protected,
    int Requests,
    int Incidents,
    long MoneyErrorMinor,
    IReadOnlyDictionary<string, long> Details);
