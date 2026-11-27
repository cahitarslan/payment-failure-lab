using PaymentFailureLab.Bank;
using PaymentFailureLab.Infrastructure;

namespace PaymentFailureLab.Tests;

public class BankTests
{
    [Fact]
    public async Task A_reference_is_charged_once_however_often_it_is_sent()
    {
        var bank = new SimulatedBank(new FaultPlan(1), timeoutBeforeCharge: 0, timeoutAfterCharge: 0);

        var charges = await Task.WhenAll(Enumerable.Range(0, 50).Select(_ => bank.ChargeAsync("order-1", 100, "pay-1", CancellationToken.None)));

        Assert.Single(bank.Charges);
        Assert.Single(charges.Select(c => c.ChargeId).Distinct());
    }

    [Fact]
    public async Task A_timeout_after_charge_still_leaves_a_charge_that_can_be_found()
    {
        var bank = new SimulatedBank(new FaultPlan(1), timeoutBeforeCharge: 0, timeoutAfterCharge: 1);

        await Assert.ThrowsAsync<BankTimeoutException>(() => bank.ChargeAsync("order-1", 100, "pay-1", CancellationToken.None));

        Assert.NotNull(bank.FindByReference("pay-1"));
    }

    [Fact]
    public void Fault_plan_is_reproducible_for_a_seed()
    {
        var first = new FaultPlan(7);
        var second = new FaultPlan(7);

        Assert.Equal(
            Enumerable.Range(0, 100).Select(_ => first.Roll(0.3)),
            Enumerable.Range(0, 100).Select(_ => second.Roll(0.3)));
    }
}
