using System.Collections.Concurrent;
using Npgsql;
using PaymentFailureLab.Infrastructure;

namespace PaymentFailureLab.Scenarios;

/// <summary>
/// Scenario 5: after a payment, another system must hear about it (shipping,
/// invoicing, e-mail). Writing to the database and publishing to a message
/// broker are two separate writes, and the process can die between them.
/// </summary>
internal sealed class S05DualWrite : IScenario
{
    public const double CrashProbability = 0.05;
    private const int Orders = 1_000;
    private const int RelayBatchSize = 10;

    private const string Schema = """
        CREATE TABLE payments (
            order_id text PRIMARY KEY,
            amount   bigint NOT NULL
        );
        CREATE TABLE outbox (
            id         bigserial PRIMARY KEY,
            message_id text NOT NULL UNIQUE,
            order_id   text NOT NULL,
            sent_at    timestamptz
        );
        -- Consumer side (the shipping service). In reality a different database.
        CREATE TABLE shipments (
            id       bigserial PRIMARY KEY,
            order_id text NOT NULL
        );
        CREATE TABLE inbox (
            message_id text PRIMARY KEY
        );
        """;

    private sealed record Message(string MessageId, string OrderId);

    public string Id => "05-dual-write";

    public string Title => "Process dies between saving the payment and publishing the event";

    public async Task<IReadOnlyList<VariantResult>> RunAsync(LabContext context, int seed, CancellationToken ct) =>
    [
        await MeasureAsync(context, seed, "commit-then-publish", false, outbox: false, publishFirst: false, dedupConsumer: false, ct),
        await MeasureAsync(context, seed, "publish-then-commit", false, outbox: false, publishFirst: true, dedupConsumer: false, ct),
        await MeasureAsync(context, seed, "outbox", false, outbox: true, publishFirst: false, dedupConsumer: false, ct),
        await MeasureAsync(context, seed, "outbox-and-inbox", true, outbox: true, publishFirst: false, dedupConsumer: true, ct),
    ];

    private static async Task<VariantResult> MeasureAsync(
        LabContext context,
        int seed,
        string variant,
        bool isProtected,
        bool outbox,
        bool publishFirst,
        bool dedupConsumer,
        CancellationToken ct)
    {
        await using var db = await LabDatabase.CreateAsync(context.ConnectionString, Schema, ct);
        var faults = new FaultPlan(seed);
        var broker = new ConcurrentQueue<Message>();

        for (var order = 0; order < Orders; order++)
        {
            var orderId = $"order-{order}";
            try
            {
                if (outbox)
                {
                    await SaveWithOutboxAsync(db, orderId, ct);
                }
                else
                {
                    await SaveAndPublishAsync(db, broker, faults, orderId, publishFirst, ct);
                }
            }
            catch (SimulatedCrashException)
            {
                // The process restarts. Nothing in memory survives; the database does.
            }
        }

        var relayCrashes = outbox ? await RelayUntilDrainedAsync(db, broker, faults, ct) : 0;
        var delivered = broker.Count;
        while (broker.TryDequeue(out var message))
        {
            await ConsumeAsync(db, message, dedupConsumer, ct);
        }

        var paid = await db.ScalarAsync<long>("SELECT count(*) FROM payments", ct);
        var paidNotShipped = await db.ScalarAsync<long>(
            "SELECT count(*) FROM payments p WHERE NOT EXISTS (SELECT 1 FROM shipments s WHERE s.order_id = p.order_id)", ct);
        var shippedNotPaid = await db.ScalarAsync<long>(
            "SELECT count(DISTINCT order_id) FROM shipments s WHERE NOT EXISTS (SELECT 1 FROM payments p WHERE p.order_id = s.order_id)", ct);
        var shippedTwice = await db.ScalarAsync<long>(
            "SELECT count(*) FROM (SELECT order_id FROM shipments GROUP BY order_id HAVING count(*) > 1) d", ct);

        return new VariantResult(
            variant,
            isProtected,
            Orders,
            (int)(paidNotShipped + shippedNotPaid + shippedTwice),
            0,
            new Dictionary<string, long>
            {
                ["paid"] = paid,
                ["paid_not_shipped"] = paidNotShipped,
                ["shipped_not_paid"] = shippedNotPaid,
                ["shipped_twice"] = shippedTwice,
                ["messages_delivered"] = delivered,
                ["relay_crashes"] = relayCrashes,
            });
    }

    /// <summary>Two writes to two systems. A crash between them leaves only one done.</summary>
    private static async Task SaveAndPublishAsync(
        LabDatabase db,
        ConcurrentQueue<Message> broker,
        FaultPlan faults,
        string orderId,
        bool publishFirst,
        CancellationToken ct)
    {
        var message = new Message(Guid.NewGuid().ToString("N"), orderId);
        await using var connection = await db.DataSource.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await connection.ExecAsync(transaction, "INSERT INTO payments (order_id, amount) VALUES ($1, 1000)", ct, orderId);

        if (publishFirst)
        {
            broker.Enqueue(message);
            CrashMaybe(faults);
            await transaction.CommitAsync(ct);
        }
        else
        {
            await transaction.CommitAsync(ct);
            CrashMaybe(faults);
            broker.Enqueue(message);
        }
    }

    /// <summary>The event is a row written in the same transaction as the payment. Either both exist or neither.</summary>
    private static async Task SaveWithOutboxAsync(LabDatabase db, string orderId, CancellationToken ct)
    {
        await using var connection = await db.DataSource.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await connection.ExecAsync(transaction, "INSERT INTO payments (order_id, amount) VALUES ($1, 1000)", ct, orderId);
        await connection.ExecAsync(transaction, "INSERT INTO outbox (message_id, order_id) VALUES ($1, $2)", ct, Guid.NewGuid().ToString("N"), orderId);
        await transaction.CommitAsync(ct);
    }

    /// <summary>
    /// A background relay publishes unsent rows and marks them sent. If it dies
    /// after publishing but before its transaction commits, the next run
    /// publishes the same rows again: delivery is at least once, never zero.
    /// </summary>
    private static async Task<int> RelayUntilDrainedAsync(LabDatabase db, ConcurrentQueue<Message> broker, FaultPlan faults, CancellationToken ct)
    {
        var crashes = 0;
        while (true)
        {
            await using var connection = await db.DataSource.OpenConnectionAsync(ct);
            await using var transaction = await connection.BeginTransactionAsync(ct);
            var batch = await ReadBatchAsync(connection, transaction, ct);
            if (batch.Count == 0)
            {
                return crashes;
            }

            try
            {
                foreach (var message in batch)
                {
                    broker.Enqueue(message);
                    CrashMaybe(faults);
                    await connection.ExecAsync(transaction, "UPDATE outbox SET sent_at = now() WHERE message_id = $1", ct, message.MessageId);
                }

                await transaction.CommitAsync(ct);
            }
            catch (SimulatedCrashException)
            {
                crashes++;
            }
        }
    }

    private static async Task<List<Message>> ReadBatchAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(
            "SELECT message_id, order_id FROM outbox WHERE sent_at IS NULL ORDER BY id LIMIT $1 FOR UPDATE SKIP LOCKED",
            connection,
            transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = RelayBatchSize });
        await using var reader = await command.ExecuteReaderAsync(ct);
        var batch = new List<Message>();
        while (await reader.ReadAsync(ct))
        {
            batch.Add(new Message(reader.GetString(0), reader.GetString(1)));
        }

        return batch;
    }

    /// <summary>The shipping service. With an inbox it remembers message ids and ignores repeats.</summary>
    private static async Task ConsumeAsync(LabDatabase db, Message message, bool dedup, CancellationToken ct)
    {
        await using var connection = await db.DataSource.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        if (dedup)
        {
            var first = await connection.ExecAsync(transaction, "INSERT INTO inbox (message_id) VALUES ($1) ON CONFLICT DO NOTHING", ct, message.MessageId);
            if (first == 0)
            {
                await transaction.CommitAsync(ct);
                return;
            }
        }

        await connection.ExecAsync(transaction, "INSERT INTO shipments (order_id) VALUES ($1)", ct, message.OrderId);
        await transaction.CommitAsync(ct);
    }

    private static void CrashMaybe(FaultPlan faults)
    {
        if (faults.Roll(CrashProbability))
        {
            throw new SimulatedCrashException();
        }
    }
}
