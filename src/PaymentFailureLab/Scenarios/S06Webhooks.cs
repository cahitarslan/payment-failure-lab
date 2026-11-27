using Npgsql;
using PaymentFailureLab.Infrastructure;

namespace PaymentFailureLab.Scenarios;

/// <summary>
/// Scenario 6: the payment provider reports status changes by webhook. Providers
/// deliver at least once and do not guarantee order, so the same event can
/// arrive twice and "pending" can arrive after "succeeded".
/// </summary>
internal sealed class S06Webhooks : IScenario
{
    public const double DuplicateProbability = 0.3;
    private const int Payments = 1_000;
    private const long Amount = 5_000;
    private const long Merchant = 0;
    private const int Workers = 8;

    private const string Schema = """
        CREATE TABLE accounts (
            id      bigint PRIMARY KEY,
            balance bigint NOT NULL
        );
        CREATE TABLE payments (
            id     bigint PRIMARY KEY,
            amount bigint NOT NULL,
            status text   NOT NULL
        );
        CREATE TABLE processed_events (
            event_id text PRIMARY KEY
        );
        """;

    private sealed record WebhookEvent(string EventId, long PaymentId, string Status);

    private delegate Task HandleAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, WebhookEvent webhook, CancellationToken ct);

    public string Id => "06-webhooks";

    public string Title => "Webhooks delivered twice and out of order";

    public async Task<IReadOnlyList<VariantResult>> RunAsync(LabContext context, int seed, CancellationToken ct) =>
    [
        await MeasureAsync(context, seed, "apply-every-event", false, ApplyEveryEventAsync, ct),
        await MeasureAsync(context, seed, "dedup-and-state-machine", true, DedupAndStateMachineAsync, ct),
    ];

    private static async Task<VariantResult> MeasureAsync(LabContext context, int seed, string variant, bool isProtected, HandleAsync handle, CancellationToken ct)
    {
        await using var db = await LabDatabase.CreateAsync(context.ConnectionString, Schema, ct);
        await db.ExecuteAsync("INSERT INTO accounts (id, balance) VALUES ($1, 0)", ct, Merchant);
        await db.ExecuteAsync("INSERT INTO payments (id, amount, status) SELECT g, $1, 'created' FROM generate_series(1, $2) g", ct, Amount, Payments);

        var faults = new FaultPlan(seed);
        var truth = new Dictionary<long, string>();
        var deliveries = new List<WebhookEvent>();
        for (long payment = 1; payment <= Payments; payment++)
        {
            var final = faults.Roll(0.9) ? "succeeded" : "failed";
            truth[payment] = final;
            foreach (var webhook in new[] { new WebhookEvent($"evt_{payment}_1", payment, "pending"), new WebhookEvent($"evt_{payment}_2", payment, final) })
            {
                deliveries.Add(webhook);
                if (faults.Roll(DuplicateProbability))
                {
                    deliveries.Add(webhook);
                }
            }
        }

        faults.Shuffle(deliveries);
        var queue = new Queue<WebhookEvent>(deliveries);
        var gate = new Lock();
        var workers = Enumerable.Range(0, Workers).Select(async _ =>
        {
            while (true)
            {
                WebhookEvent? next;
                lock (gate)
                {
                    if (!queue.TryDequeue(out next))
                    {
                        return;
                    }
                }

                await using var connection = await db.DataSource.OpenConnectionAsync(ct);
                await using var transaction = await connection.BeginTransactionAsync(ct);
                await handle(connection, transaction, next, ct);
                await transaction.CommitAsync(ct);
            }
        });
        await Task.WhenAll(workers);

        var wrongStatus = 0;
        await using (var command = db.DataSource.CreateCommand("SELECT id, status FROM payments"))
        await using (var reader = await command.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                if (reader.GetString(1) != truth[reader.GetInt64(0)])
                {
                    wrongStatus++;
                }
            }
        }

        var expectedCredit = truth.Values.Count(s => s == "succeeded") * Amount;
        var credited = await db.ScalarAsync<long>("SELECT balance FROM accounts WHERE id = $1", ct, Merchant);
        var outOfOrder = CountOutOfOrder(deliveries);

        return new VariantResult(
            variant,
            isProtected,
            deliveries.Count,
            wrongStatus + (int)(Math.Abs(credited - expectedCredit) / Amount),
            Math.Abs(credited - expectedCredit),
            new Dictionary<string, long>
            {
                ["deliveries"] = deliveries.Count,
                ["duplicate_deliveries"] = deliveries.Count - (Payments * 2),
                ["payments_with_final_before_pending"] = outOfOrder,
                ["wrong_final_status"] = wrongStatus,
                ["merchant_credit_expected"] = expectedCredit,
                ["merchant_credit_actual"] = credited,
            });
    }

    /// <summary>Sets whatever status the event says and credits the merchant on every "succeeded".</summary>
    private static async Task ApplyEveryEventAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, WebhookEvent webhook, CancellationToken ct)
    {
        await connection.ExecAsync(transaction, "UPDATE payments SET status = $2 WHERE id = $1", ct, webhook.PaymentId, webhook.Status);
        if (webhook.Status == "succeeded")
        {
            await connection.ExecAsync(transaction, "UPDATE accounts SET balance = balance + $2 WHERE id = $1", ct, Merchant, Amount);
        }
    }

    /// <summary>
    /// 1) An event id is processed once (stored in the same transaction).
    /// 2) A status may only move forward: created → pending → succeeded/failed.
    ///    The guard is part of the UPDATE, so the database applies it atomically.
    /// 3) Money moves only on the transition into "succeeded", not on the event.
    /// </summary>
    private static async Task DedupAndStateMachineAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, WebhookEvent webhook, CancellationToken ct)
    {
        var first = await connection.ExecAsync(transaction, "INSERT INTO processed_events (event_id) VALUES ($1) ON CONFLICT DO NOTHING", ct, webhook.EventId);
        if (first == 0)
        {
            return;
        }

        string[] allowedFrom = webhook.Status switch
        {
            "pending" => ["created"],
            "succeeded" or "failed" => ["created", "pending"],
            _ => [],
        };

        var moved = await connection.ExecAsync(
            transaction,
            "UPDATE payments SET status = $2 WHERE id = $1 AND status = ANY($3)",
            ct,
            webhook.PaymentId,
            webhook.Status,
            allowedFrom);

        if (moved == 1 && webhook.Status == "succeeded")
        {
            await connection.ExecAsync(transaction, "UPDATE accounts SET balance = balance + $2 WHERE id = $1", ct, Merchant, Amount);
        }
    }

    private static int CountOutOfOrder(List<WebhookEvent> deliveries)
    {
        var firstSeen = new Dictionary<long, string>();
        foreach (var webhook in deliveries)
        {
            firstSeen.TryAdd(webhook.PaymentId, webhook.Status);
        }

        return firstSeen.Values.Count(status => status != "pending");
    }
}
