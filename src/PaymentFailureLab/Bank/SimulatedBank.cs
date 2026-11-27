using System.Collections.Concurrent;
using PaymentFailureLab.Infrastructure;

namespace PaymentFailureLab.Bank;

internal sealed record BankCharge(string ChargeId, string? Reference, string OrderId, long Amount)
{
    /// <summary>Set when the bank later reverses the charge on its side (fraud check, chargeback).</summary>
    public bool Reversed { get; set; }
}

/// <summary>The call did not return in time. The charge may or may not have happened.</summary>
internal sealed class BankTimeoutException() : Exception("The bank did not answer in time.");

/// <summary>
/// An in-memory stand-in for an acquiring bank. It is not a model of any real
/// bank API; it only reproduces the behaviours that matter here: a timeout can
/// happen before or after the money is taken, and a request that carries a
/// reference is executed at most once per reference.
/// </summary>
internal sealed class SimulatedBank(FaultPlan faults, double timeoutBeforeCharge, double timeoutAfterCharge)
{
    private readonly ConcurrentQueue<BankCharge> _charges = new();
    private readonly ConcurrentDictionary<string, BankCharge> _byReference = new();
    private readonly Lock _referenceGate = new();
    private int _sequence;

    public IReadOnlyCollection<BankCharge> Charges => _charges;

    public async Task<BankCharge> ChargeAsync(string orderId, long amount, string? reference, CancellationToken ct)
    {
        await Task.Yield();
        ct.ThrowIfCancellationRequested();

        if (faults.Roll(timeoutBeforeCharge))
        {
            throw new BankTimeoutException();
        }

        var charge = reference is null ? Record(orderId, amount, null) : RecordOnce(orderId, amount, reference);

        if (faults.Roll(timeoutAfterCharge))
        {
            throw new BankTimeoutException();
        }

        return charge;
    }

    /// <summary>The status query most acquirers offer: "what happened to my request with this reference?"</summary>
    public BankCharge? FindByReference(string reference) => _byReference.GetValueOrDefault(reference);

    /// <summary>Reverses a share of charges on the bank side without telling the merchant.</summary>
    public int ReverseSilently(double probability)
    {
        var reversed = 0;
        foreach (var charge in _charges.Where(_ => faults.Roll(probability)))
        {
            charge.Reversed = true;
            reversed++;
        }

        return reversed;
    }

    private BankCharge RecordOnce(string orderId, long amount, string reference)
    {
        lock (_referenceGate)
        {
            if (_byReference.TryGetValue(reference, out var existing))
            {
                return existing;
            }

            var charge = Record(orderId, amount, reference);
            _byReference[reference] = charge;
            return charge;
        }
    }

    private BankCharge Record(string orderId, long amount, string? reference)
    {
        var charge = new BankCharge($"ch_{Interlocked.Increment(ref _sequence)}", reference, orderId, amount);
        _charges.Enqueue(charge);
        return charge;
    }
}
