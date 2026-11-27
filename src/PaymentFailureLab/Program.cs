using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Npgsql;
using PaymentFailureLab.Scenarios;

// Runs every scenario N times against a real PostgreSQL and writes the raw
// results plus a summary table. Usage:
//   dotnet run --project src/PaymentFailureLab -c Release -- [--runs 10] [--only 02-overdraft]
// Connection string: LAB_POSTGRES, default Host=localhost;Username=postgres;Password=postgres
var runs = ReadOption(args, "--runs") is { } r ? int.Parse(r, CultureInfo.InvariantCulture) : 10;
var only = ReadOption(args, "--only");
var connectionString = Environment.GetEnvironmentVariable("LAB_POSTGRES")
    ?? "Host=localhost;Username=postgres;Password=postgres";
var outputDirectory = ReadOption(args, "--out") ?? "results";

IScenario[] scenarios =
[
    new S01DuplicateRequests(),
    new S02Overdraft(),
    new S03Deadlock(),
    new S04BankTimeout(),
    new S05DualWrite(),
    new S06Webhooks(),
    new S07Refunds(),
    new S08Rounding(),
    new S09Reconciliation(),
];

using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cancellation.Cancel();
};

var context = new LabContext(connectionString);
var environment = await DescribeEnvironmentAsync(connectionString, cancellation.Token);
var records = new List<RunRecord>();

foreach (var scenario in scenarios.Where(s => only is null || s.Id == only))
{
    for (var run = 1; run <= runs; run++)
    {
        var stopwatch = Stopwatch.StartNew();
        var results = await scenario.RunAsync(context, seed: run, cancellation.Token);
        stopwatch.Stop();
        records.AddRange(results.Select(v => new RunRecord(scenario.Id, scenario.Title, run, v)));
        Console.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"{scenario.Id} run {run}/{runs} {stopwatch.ElapsedMilliseconds} ms: {string.Join(", ", results.Select(v => $"{v.Variant}={v.Incidents}"))}"));
    }
}

Directory.CreateDirectory(outputDirectory);
var json = JsonSerializer.Serialize(
    new { environment, runs, records },
    new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower, DictionaryKeyPolicy = null });
await File.WriteAllTextAsync(Path.Combine(outputDirectory, "results.json"), json, cancellation.Token);
await File.WriteAllTextAsync(Path.Combine(outputDirectory, "summary.md"), Summarize(records, environment, runs), cancellation.Token);
Console.WriteLine($"Wrote {records.Count} records to {Path.GetFullPath(outputDirectory)}");
return 0;

static string? ReadOption(string[] args, string name)
{
    var index = Array.IndexOf(args, name);
    return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
}

static async Task<Dictionary<string, string>> DescribeEnvironmentAsync(string connectionString, CancellationToken ct)
{
    await using var dataSource = NpgsqlDataSource.Create(connectionString);
    await using var command = dataSource.CreateCommand("SHOW server_version");
    var version = (string)(await command.ExecuteScalarAsync(ct))!;
    return new Dictionary<string, string>
    {
        ["postgres"] = version,
        ["dotnet"] = Environment.Version.ToString(),
        ["os"] = System.Runtime.InteropServices.RuntimeInformation.OSDescription,
        ["cpu_count"] = Environment.ProcessorCount.ToString(CultureInfo.InvariantCulture),
        ["measured_at_utc"] = DateTime.UtcNow.ToString("u", CultureInfo.InvariantCulture),
    };
}

static string Summarize(List<RunRecord> records, Dictionary<string, string> environment, int runs)
{
    var text = new StringBuilder();
    text.AppendLine(CultureInfo.InvariantCulture, $"# Results ({runs} runs per scenario)");
    text.AppendLine();
    text.AppendLine(CultureInfo.InvariantCulture, $"PostgreSQL {environment["postgres"]}, .NET {environment["dotnet"]}, {environment["cpu_count"]} CPUs, {environment["measured_at_utc"]}.");
    text.AppendLine();
    text.AppendLine("| Scenario | Variant | Protected | Requests | Incidents (median, min-max) | Wrong money, kuruş (median, min-max) |");
    text.AppendLine("|---|---|---|---:|---:|---:|");
    foreach (var group in records.GroupBy(r => (r.ScenarioId, r.Result.Variant)))
    {
        var incidents = group.Select(r => (long)r.Result.Incidents).ToList();
        var money = group.Select(r => r.Result.MoneyErrorMinor).ToList();
        var first = group.First().Result;
        text.AppendLine(CultureInfo.InvariantCulture,
            $"| {group.Key.ScenarioId} | {group.Key.Variant} | {(first.Protected ? "yes" : "no")} | {first.Requests} | {Describe(incidents)} | {Describe(money)} |");
    }

    return text.ToString();
}

static string Describe(List<long> values)
{
    var sorted = values.Order().ToList();
    var median = sorted.Count % 2 == 1 ? sorted[sorted.Count / 2] : (sorted[(sorted.Count / 2) - 1] + sorted[sorted.Count / 2]) / 2;
    return string.Create(CultureInfo.InvariantCulture, $"{median:N0} ({sorted[0]:N0}-{sorted[^1]:N0})");
}

internal sealed record RunRecord(string ScenarioId, string Title, int Run, VariantResult Result);
