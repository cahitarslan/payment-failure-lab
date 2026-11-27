using PaymentFailureLab.Scenarios;

namespace PaymentFailureLab.Tests;

/// <summary>
/// Runs every scenario once against a real PostgreSQL. The claim under test is
/// the one the article makes: protected variants never produce a wrong outcome.
/// Connection: LAB_POSTGRES, default localhost with postgres/postgres.
/// </summary>
public class ScenarioTests
{
    private static readonly LabContext Context = new(
        Environment.GetEnvironmentVariable("LAB_POSTGRES") ?? "Host=localhost;Username=postgres;Password=postgres");

    public static TheoryData<string> AllScenarios() =>
    [
        "01-duplicate-requests", "02-overdraft", "03-deadlock", "04-bank-timeout", "05-dual-write",
        "06-webhooks", "07-refunds", "08-rounding",
    ];

    [Theory]
    [MemberData(nameof(AllScenarios))]
    public async Task Protected_variants_have_no_incidents(string id)
    {
        var results = await Create(id).RunAsync(Context, seed: 1, CancellationToken.None);

        Assert.All(results.Where(r => r.Protected), r =>
        {
            Assert.Equal(0, r.Incidents);
            Assert.Equal(0, r.MoneyErrorMinor);
        });
    }

    [Theory]
    [InlineData("04-bank-timeout")]
    [InlineData("05-dual-write")]
    [InlineData("06-webhooks")]
    [InlineData("08-rounding")]
    public async Task Seeded_naive_variants_do_fail(string id)
    {
        var results = await Create(id).RunAsync(Context, seed: 1, CancellationToken.None);

        Assert.All(results.Where(r => !r.Protected), r => Assert.True(r.Incidents > 0, $"{r.Variant} had no incidents"));
    }

    [Fact]
    public async Task Reconciliation_finds_exactly_the_injected_reversals_in_the_protected_pipeline()
    {
        var results = await new S09Reconciliation().RunAsync(Context, seed: 1, CancellationToken.None);
        var protectedRun = results.Single(r => r.Protected);

        Assert.Equal(protectedRun.Details["silent_reversals_injected"], protectedRun.Incidents);
        Assert.Equal(0, protectedRun.Details["only_at_bank"]);
    }

    private static IScenario Create(string id) => id switch
    {
        "01-duplicate-requests" => new S01DuplicateRequests(),
        "02-overdraft" => new S02Overdraft(),
        "03-deadlock" => new S03Deadlock(),
        "04-bank-timeout" => new S04BankTimeout(),
        "05-dual-write" => new S05DualWrite(),
        "06-webhooks" => new S06Webhooks(),
        "07-refunds" => new S07Refunds(),
        "08-rounding" => new S08Rounding(),
        _ => throw new ArgumentOutOfRangeException(nameof(id), id, "Unknown scenario."),
    };
}
