namespace PaymentFailureLab.Scenarios;

/// <summary>
/// Scenario 8: arithmetic. No database and no concurrency, only the number type.
/// Every amount from 0,01 TL to 10.000,00 TL (1,000,000 amounts) goes through
/// two everyday calculations:
///   a) a commission at five common rates, rounded half up to the kuruş,
///   b) splitting the amount into 3 equal instalments.
/// </summary>
internal sealed class S08Rounding : IScenario
{
    public const long MaxAmountMinor = 1_000_000;
    private const int Instalments = 3;

    /// <summary>Rates in basis points: 1%, 1.75%, 1.8%, 10%, 20%.</summary>
    public static readonly int[] RatesBasisPoints = [100, 175, 180, 1_000, 2_000];

    public string Id => "08-rounding";

    public string Title => "Commission and instalments: double vs decimal, rounding vs allocation";

    public Task<IReadOnlyList<VariantResult>> RunAsync(LabContext context, int seed, CancellationToken ct)
    {
        IReadOnlyList<VariantResult> results =
        [
            Commission("commission-double", useDouble: true),
            Commission("commission-decimal", useDouble: false),
            Split("instalments-round-each", allocateRemainder: false),
            Split("instalments-allocate-remainder", allocateRemainder: true),
        ];
        return Task.FromResult(results);
    }

    /// <summary>Exact commission in kuruş: amount × rate / 10,000, rounded half up, in integers only.</summary>
    internal static long CommissionExact(long amountMinor, int basisPoints) => ((amountMinor * basisPoints) + 5_000) / 10_000;

    /// <summary>The same rule written the way it often is: TL as double, Math.Round to 2 decimals.</summary>
    internal static long CommissionDouble(long amountMinor, int basisPoints)
    {
        var lira = amountMinor / 100.0;
        var commission = Math.Round(lira * (basisPoints / 10_000.0), 2, MidpointRounding.AwayFromZero);
        return (long)Math.Round(commission * 100, MidpointRounding.AwayFromZero);
    }

    /// <summary>The same rule with decimal, a base-10 type: 0.0175 is stored exactly.</summary>
    internal static long CommissionDecimal(long amountMinor, int basisPoints)
    {
        var lira = amountMinor / 100m;
        var commission = Math.Round(lira * (basisPoints / 10_000m), 2, MidpointRounding.AwayFromZero);
        return (long)(commission * 100);
    }

    /// <summary>Splits into equal parts and gives the leftover kuruş to the first parts, so the parts always add up.</summary>
    internal static long[] Allocate(long amountMinor, int parts)
    {
        var share = amountMinor / parts;
        var remainder = amountMinor % parts;
        return [.. Enumerable.Range(0, parts).Select(i => share + (i < remainder ? 1 : 0))];
    }

    /// <summary>Divides, rounds each instalment to the kuruş and keeps the same value for every part.</summary>
    internal static long[] RoundEach(long amountMinor, int parts)
    {
        var each = (long)Math.Round(amountMinor / (double)parts, MidpointRounding.AwayFromZero);
        return [.. Enumerable.Repeat(each, parts)];
    }

    private static VariantResult Commission(string variant, bool useDouble)
    {
        long wrong = 0, error = 0;
        var details = new Dictionary<string, long>();
        foreach (var rate in RatesBasisPoints)
        {
            long wrongAtRate = 0;
            for (long amount = 1; amount <= MaxAmountMinor; amount++)
            {
                var exact = CommissionExact(amount, rate);
                var computed = useDouble ? CommissionDouble(amount, rate) : CommissionDecimal(amount, rate);
                if (computed != exact)
                {
                    wrongAtRate++;
                    error += Math.Abs(computed - exact);
                }
            }

            details[$"wrong_at_{rate}_bp"] = wrongAtRate;
            wrong += wrongAtRate;
        }

        return new VariantResult(variant, !useDouble, (int)(MaxAmountMinor * RatesBasisPoints.Length), (int)wrong, error, details);
    }
    private static VariantResult Split(string variant, bool allocateRemainder)
    {
        long wrong = 0, created = 0, lost = 0;
        for (long amount = Instalments; amount <= MaxAmountMinor; amount++)
        {
            var parts = allocateRemainder ? Allocate(amount, Instalments) : RoundEach(amount, Instalments);
            var difference = parts.Sum() - amount;
            if (difference != 0)
            {
                wrong++;
                if (difference > 0)
                {
                    created += difference;
                }
                else
                {
                    lost -= difference;
                }
            }
        }

        return new VariantResult(
            variant,
            allocateRemainder,
            (int)(MaxAmountMinor - Instalments + 1),
            (int)wrong,
            created + lost,
            new Dictionary<string, long>
            {
                ["amounts_where_parts_do_not_add_up"] = wrong,
                ["kurus_charged_too_much"] = created,
                ["kurus_charged_too_little"] = lost,
            });
    }
}
