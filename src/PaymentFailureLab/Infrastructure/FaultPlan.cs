namespace PaymentFailureLab.Infrastructure;

/// <summary>
/// Seeded, thread-safe dice for fault injection. The same seed produces the
/// same sequence of rolls, so a run with injected crashes can be repeated.
/// Under concurrency the order in which callers take rolls can differ, so only
/// sequential scenarios are fully deterministic.
/// </summary>
internal sealed class FaultPlan(int seed)
{
    private readonly Random _random = new(seed);
    private readonly Lock _gate = new();

    public bool Roll(double probability)
    {
        lock (_gate)
        {
            return _random.NextDouble() < probability;
        }
    }

    public int Next(int maxExclusive)
    {
        lock (_gate)
        {
            return _random.Next(maxExclusive);
        }
    }

    public void Shuffle<T>(IList<T> items)
    {
        lock (_gate)
        {
            for (var i = items.Count - 1; i > 0; i--)
            {
                var j = _random.Next(i + 1);
                (items[i], items[j]) = (items[j], items[i]);
            }
        }
    }
}

/// <summary>Thrown where a real process would have died: nothing after this point runs.</summary>
internal sealed class SimulatedCrashException() : Exception("Simulated process crash.");
