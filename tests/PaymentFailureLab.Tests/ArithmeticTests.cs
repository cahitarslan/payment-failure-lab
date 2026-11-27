using PaymentFailureLab.Scenarios;

namespace PaymentFailureLab.Tests;

public class ArithmeticTests
{
    [Theory]
    [InlineData(10_000, 175, 175)] // 100,00 TL at 1.75% = 1,75 TL
    [InlineData(35, 1_000, 4)] // 0,35 TL at 10% = 0,035 TL, half up = 0,04 TL
    [InlineData(1_035, 1_000, 104)] // 10,35 TL at 10% = 1,035 TL, half up = 1,04 TL
    public void Exact_commission_rounds_half_up(long amount, int basisPoints, long expected) =>
        Assert.Equal(expected, S08Rounding.CommissionExact(amount, basisPoints));

    [Theory]
    [InlineData(35, 1_000)]
    [InlineData(1_035, 1_000)]
    public void Double_commission_loses_a_kurus_on_known_amounts(long amount, int basisPoints)
    {
        // 0.035 is stored as 0.034999999999999996, so it rounds down.
        Assert.Equal(S08Rounding.CommissionExact(amount, basisPoints) - 1, S08Rounding.CommissionDouble(amount, basisPoints));
        Assert.Equal(S08Rounding.CommissionExact(amount, basisPoints), S08Rounding.CommissionDecimal(amount, basisPoints));
    }

    [Theory]
    [InlineData(10_000, 3)]
    [InlineData(1, 3)]
    [InlineData(99_999, 9)]
    public void Allocation_always_adds_up_and_parts_differ_by_at_most_one(long amount, int parts)
    {
        var split = S08Rounding.Allocate(amount, parts);

        Assert.Equal(amount, split.Sum());
        Assert.True(split.Max() - split.Min() <= 1);
    }

    [Fact]
    public void Rounding_each_instalment_does_not_add_up() =>
        Assert.Equal(9_999, S08Rounding.RoundEach(10_000, 3).Sum());
}
