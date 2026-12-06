using System;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Foundatio.Messaging;
using Foundatio.Messaging.Transport;
using Foundatio.Tests.Messaging;
using Foundatio.Tests.Utility;
using Microsoft.Data.SqlClient;
using Xunit;

namespace Foundatio.SqlServer.Tests.Messaging;

/// <summary>Runs the transport conformance suite against SQL Server, plus what only the SQL Server transport does.</summary>
public class SqlServerMessageTransportTests(ITestOutputHelper output) : MessageTransportTestsBase(output)
{
    private string? _connectionString;

    protected string ConnectionString => _connectionString ?? throw new InvalidOperationException("The database is not ready.");

    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        Assert.SkipWhen(SqlServerTestDatabase.ConfiguredConnectionString is null, "SqlServerConnectionString is not configured.");
        _connectionString = await SqlServerTestDatabase.GetAsync();
    }

    protected override IMessageTransport CreateTransport() => new SqlServerMessageTransport(ConnectionString, CreateOptions());

    protected override IMessageTransport CreateTransportWithClock(TimeProvider timeProvider) => new SqlServerMessageTransport(ConnectionString, CreateOptions() with { TimeProvider = timeProvider });

    protected SqlServerMessageTransportOptions CreateOptions() => new() { LoggerFactory = Log, InstanceSubscriptionTimeout = TimeSpan.FromSeconds(10) };

    [Fact]
    public async Task Send_InsideATransactionScope_IsDeliveredOnlyWhenTheTransactionCommits()
    {
        // Arrange
        var queue = MessageSource.Queue("tx-" + Guid.NewGuid().ToString("N")[..8]);
        var topic = "tx-topic-" + Guid.NewGuid().ToString("N")[..8];
        var subscription = MessageSource.Subscription(topic, "service");
        await using var queueReceiver = await Transport.CreateReceiverAsync(queue, new ReceiverOptions(), TestCancellationToken);
        await using var subscriptionReceiver = await Transport.CreateReceiverAsync(subscription, new ReceiverOptions(), TestCancellationToken);
        await using var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync(TestCancellationToken);

        // Act
        await using (var transaction = (SqlTransaction)await connection.BeginTransactionAsync(TestCancellationToken))
        {
            using (new SqlServerTransactionScope(transaction))
            {
                await Transport.SendAsync(MessageDestination.Queue(queue.Name), [Outgoing("committed")], TestCancellationToken);
                await Transport.SendAsync(MessageDestination.Topic(topic), [Outgoing("committed-event")], TestCancellationToken);
            }

            Assert.Empty(await queueReceiver.ReceiveAsync(10, TimeSpan.FromMilliseconds(300), TestCancellationToken));
            await transaction.CommitAsync(TestCancellationToken);
        }

        await using (var transaction = (SqlTransaction)await connection.BeginTransactionAsync(TestCancellationToken))
        {
            using (new SqlServerTransactionScope(transaction))
            {
                await Transport.SendAsync(MessageDestination.Queue(queue.Name), [Outgoing("rolled-back")], TestCancellationToken);
                await Transport.SendAsync(MessageDestination.Topic(topic), [Outgoing("rolled-back-event")], TestCancellationToken);
            }

            await transaction.RollbackAsync(TestCancellationToken);
        }

        await Transport.SendAsync(MessageDestination.Queue(queue.Name), [Outgoing("canary")], TestCancellationToken);
        await Transport.SendAsync(MessageDestination.Topic(topic), [Outgoing("canary-event")], TestCancellationToken);

        // Assert
        Assert.Equal(["committed", "canary"], await ReceiveIdsAsync(queueReceiver, "canary"));
        Assert.Equal(["committed-event", "canary-event"], await ReceiveIdsAsync(subscriptionReceiver, "canary-event"));
    }

    [Fact]
    public async Task Send_ThroughAConnectionOpenedInAnAmbientTransactionScope_JoinsIt()
    {
        // Arrange: a transport whose schema is created by the first send, inside the ambient transaction.
        var options = CreateOptions() with { Schema = "amb_" + Guid.NewGuid().ToString("N")[..8] };
        await using var transport = new SqlServerMessageTransport(ConnectionString, options);
        IMessageTransport sender = transport;
        var queue = MessageSource.Queue("ambient-" + Guid.NewGuid().ToString("N")[..8]);

        // Act
        foreach (var (id, complete) in new[] { ("rolled-back", false), ("committed", true) })
        {
            using var ambient = new System.Transactions.TransactionScope(System.Transactions.TransactionScopeAsyncFlowOption.Enabled);
            await using (var connection = new SqlConnection(ConnectionString))
            {
                await connection.OpenAsync(TestCancellationToken);
                using (new SqlServerTransactionScope(connection))
                    await sender.SendAsync(MessageDestination.Queue(queue.Name), [Outgoing(id)], TestCancellationToken);
            }

            if (complete)
                ambient.Complete();
        }

        using (new System.Transactions.TransactionScope(System.Transactions.TransactionScopeAsyncFlowOption.Enabled))
            await sender.SendAsync(MessageDestination.Queue(queue.Name), [Outgoing("not-enlisted")], TestCancellationToken);
        await sender.SendAsync(MessageDestination.Queue(queue.Name), [Outgoing("canary")], TestCancellationToken);

        // Assert: only the transport's own connections stay out of the ambient transaction.
        await using var receiver = await sender.CreateReceiverAsync(queue, new ReceiverOptions(), TestCancellationToken);
        Assert.Equal(["committed", "not-enlisted", "canary"], await ReceiveIdsAsync(receiver, "canary"));
    }

    [Fact]
    public async Task Send_WithADeduplicationIdInsideAnOpenTransaction_DoesNotBlockOtherSendsAndSurvivesDuplicates()
    {
        // Arrange: a transport of its own, so the deduplication table is nearly empty and a key-range lock would cover most of it.
        var options = CreateOptions() with { Schema = "dedup_" + Guid.NewGuid().ToString("N")[..8] };
        await using var transport = new SqlServerMessageTransport(ConnectionString, options);
        IMessageTransport sender = transport;
        var queue = MessageSource.Queue("dedup-" + Guid.NewGuid().ToString("N")[..8]);
        await sender.SendAsync(MessageDestination.Queue(queue.Name), [Outgoing("warm-up")], TestCancellationToken);
        await using var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync(TestCancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(TestCancellationToken);
        using (new SqlServerTransactionScope(transaction))
        {
            await sender.SendAsync(MessageDestination.Queue(queue.Name), [Outgoing("in-tx") with { DeduplicationId = "m-dedup" }], TestCancellationToken);
            await sender.SendAsync(MessageDestination.Queue(queue.Name), [Outgoing("in-tx-again") with { DeduplicationId = "m-dedup" }], TestCancellationToken);
        }

        // Act: sends with other deduplication ids, from another connection, while the transaction is open.
        await Task.WhenAll(new[] { "a-dedup", "n-dedup", "z-dedup" }.Select(id =>
            sender.SendAsync(MessageDestination.Queue(queue.Name), [Outgoing(id) with { DeduplicationId = id }], TestCancellationToken)))
            .WaitAsync(TimeSpan.FromSeconds(5), TestCancellationToken);
        using (new SqlServerTransactionScope(transaction))
            await sender.SendAsync(MessageDestination.Queue(queue.Name), [Outgoing("last")], TestCancellationToken);
        await transaction.CommitAsync(TestCancellationToken);

        // Assert
        await using var receiver = await sender.CreateReceiverAsync(queue, new ReceiverOptions(), TestCancellationToken);
        var ids = await ReceiveIdsAsync(receiver, "last");
        Assert.Equal(new[] { "warm-up", "in-tx", "a-dedup", "n-dedup", "z-dedup", "last" }.Order(), ids.Order());
    }

    [Fact]
    public async Task Receive_OfMessagesAnotherProcessSends_DoesNotWaitForAPoll()
    {
        // Arrange: receivers that would not poll again for a minute, and a transport of another process.
        var options = CreateOptions() with { MinPollInterval = TimeSpan.FromMinutes(1), MaxPollInterval = TimeSpan.FromMinutes(1) };
        await using var receiving = new SqlServerMessageTransport(ConnectionString, options);
        await using var sending = new SqlServerMessageTransport(ConnectionString, CreateOptions());
        var queue = MessageSource.Queue("watch-" + Guid.NewGuid().ToString("N")[..8]);
        var topic = "watch-topic-" + Guid.NewGuid().ToString("N")[..8];
        var subscription = MessageSource.Subscription(topic, "service");
        await using var queueReceiver = await ((IMessageTransport)receiving).CreateReceiverAsync(queue, new ReceiverOptions(), TestCancellationToken);
        await using var subscriptionReceiver = await ((IMessageTransport)receiving).CreateReceiverAsync(subscription, new ReceiverOptions(), TestCancellationToken);
        var queued = queueReceiver.ReceiveAsync(10, TimeSpan.FromSeconds(30), TestCancellationToken);
        var published = subscriptionReceiver.ReceiveAsync(10, TimeSpan.FromSeconds(30), TestCancellationToken);
        await Task.Delay(300, TestCancellationToken);
        Assert.False(queued.IsCompleted);

        // Act
        await ((IMessageTransport)sending).SendAsync(MessageDestination.Queue(queue.Name), [Outgoing("sent")], TestCancellationToken);
        await ((IMessageTransport)sending).SendAsync(MessageDestination.Topic(topic), [Outgoing("published")], TestCancellationToken);

        // Assert
        var timeout = TimeSpan.FromSeconds(5);
        Assert.Equal(["sent"], (await queued.WaitAsync(timeout, TestCancellationToken)).Select(m => m.MessageId));
        Assert.Equal(["published"], (await published.WaitAsync(timeout, TestCancellationToken)).Select(m => m.MessageId));
    }

    [Fact]
    public async Task Receive_WithWatchForNewMessagesOff_WaitsForItsPoll()
    {
        var options = CreateOptions() with { WatchForNewMessages = false, MinPollInterval = TimeSpan.FromMinutes(1), MaxPollInterval = TimeSpan.FromMinutes(1) };
        await using var receiving = new SqlServerMessageTransport(ConnectionString, options);
        await using var sending = new SqlServerMessageTransport(ConnectionString, CreateOptions());
        var queue = MessageSource.Queue("nowatch-" + Guid.NewGuid().ToString("N")[..8]);
        await using var receiver = await ((IMessageTransport)receiving).CreateReceiverAsync(queue, new ReceiverOptions(), TestCancellationToken);
        var received = receiver.ReceiveAsync(10, TimeSpan.FromSeconds(2), TestCancellationToken);
        await Task.Delay(300, TestCancellationToken);

        await ((IMessageTransport)sending).SendAsync(MessageDestination.Queue(queue.Name), [Outgoing("sent")], TestCancellationToken);

        // Found by the poll the receive makes once its wait is over.
        await Task.Delay(600, TestCancellationToken);
        Assert.False(received.IsCompleted);
        Assert.Equal(["sent"], (await received.WaitAsync(TimeSpan.FromSeconds(5), TestCancellationToken)).Select(m => m.MessageId));
    }

    [Fact]
    public async Task InstanceSubscriptionReceivers_WhenDisposed_LeaveNoWakeUpEntriesBehind()
    {
        await using var transport = new SqlServerMessageTransport(ConnectionString, CreateOptions());
        IMessageTransport receiving = transport;
        string topic = "pulses-" + Guid.NewGuid().ToString("N")[..8];
        await using var queue = await receiving.CreateReceiverAsync(MessageSource.Queue(topic), new ReceiverOptions(), TestCancellationToken);
        int before = transport.PulseCount;

        int waitingBefore = transport.WaitingSourceCount;

        for (int i = 0; i < 5; i++)
        {
            await using var receiver = await receiving.CreateReceiverAsync(MessageSource.InstanceSubscription(topic, "instance"), new ReceiverOptions(), TestCancellationToken);
            Assert.Empty(await receiver.ReceiveAsync(1, TimeSpan.FromMilliseconds(50), TestCancellationToken));
            Assert.Equal(before + 1, transport.PulseCount);
        }

        Assert.Equal(before, transport.PulseCount);
        Assert.Equal(waitingBefore, transport.WaitingSourceCount);
    }

    [Fact]
    public async Task InstanceSubscription_WhoseHeartbeatLapsed_GetsNoMoreCopies()
    {
        // Arrange
        string topic = "lapsed-" + Guid.NewGuid().ToString("N")[..8];
        var options = CreateOptions() with { InstanceSubscriptionTimeout = TimeSpan.FromSeconds(1) };
        await using var crashed = new SqlServerMessageTransport(ConnectionString, options);
        await using var lapsed = await ((IMessageTransport)crashed).CreateReceiverAsync(MessageSource.InstanceSubscription(topic, "crashed"), new ReceiverOptions(), TestCancellationToken);
        await using var live = await Transport.CreateReceiverAsync(MessageSource.InstanceSubscription(topic, "live"), new ReceiverOptions(), TestCancellationToken);

        // Act: let the subscription lapse without removing it, as when its process dies.
        await LapseAsync("crashed");
        await Transport.SendAsync(MessageDestination.Topic(topic), [Outgoing("after-lapse")], TestCancellationToken);

        // Assert
        Assert.Equal(["after-lapse"], await ReceiveIdsAsync(live, "after-lapse"));
        Assert.Equal(1, await CountSubscriptionsAsync(topic));
        await Assert.ThrowsAsync<MessageReceiverFaultedException>(() => lapsed.ReceiveAsync(10, TimeSpan.FromSeconds(1), TestCancellationToken));
    }

    /// <summary>
    /// Idle receivers poll, and instance subscriptions heartbeat, on timers; every statement they run is recognisable,
    /// so a tracing filter can drop the spans they would otherwise produce several times a second.
    /// </summary>
    [Fact]
    public async Task IdleReceivers_TagEveryStatementTheyRunOnATimer()
    {
        // Arrange
        string schema = "idle_" + Guid.NewGuid().ToString("N")[..8];
        string topic = "idle-" + Guid.NewGuid().ToString("N")[..8];
        await using var transport = new SqlServerMessageTransport(ConnectionString, CreateOptions() with { Schema = schema, InstanceSubscriptionTimeout = TimeSpan.FromSeconds(1.2) });
        IMessageTransport receiving = transport;
        await using var queue = await receiving.CreateReceiverAsync(MessageSource.Queue(topic), new ReceiverOptions(), TestCancellationToken);
        await using var instance = await receiving.CreateReceiverAsync(MessageSource.InstanceSubscription(topic, "instance"), new ReceiverOptions(), TestCancellationToken);
        using var recorder = new SqlClientCommandRecorder(command => command.CommandText.Contains($"[{schema}]", StringComparison.Ordinal));
        recorder.Start();

        // Act
        await Task.WhenAll(
            queue.ReceiveAsync(10, TimeSpan.FromMilliseconds(1500), TestCancellationToken),
            instance.ReceiveAsync(10, TimeSpan.FromMilliseconds(1500), TestCancellationToken));

        // Assert
        var commands = recorder.Commands;
        Assert.True(commands.Count >= 4, recorder.ToString());
        Assert.Contains(commands, c => c.Text.Contains("SET expires_at", StringComparison.Ordinal));
        Assert.All(commands, c => Assert.True(c.IsBackground, c.Text));
    }

    [Fact]
    public async Task Pruning_RemovesLapsedInstanceSubscriptionsAndExpiredDeduplicationIds()
    {
        // Arrange: a lapsed instance subscription with a message, and a deduplication id past its window.
        string topic = "prune-" + Guid.NewGuid().ToString("N")[..8];
        string hint = "pruned" + Guid.NewGuid().ToString("N")[..6];
        string deduplicationId = "prune-" + Guid.NewGuid().ToString("N");
        await using (var shortWindow = new SqlServerMessageTransport(ConnectionString, CreateOptions() with { DeduplicationWindow = TimeSpan.FromMilliseconds(1) }))
            await ((IMessageTransport)shortWindow).SendAsync(MessageDestination.Queue(topic), [Outgoing("deduplicated") with { DeduplicationId = deduplicationId }], TestCancellationToken);

        // As a process that died leaves them: its receiver never removed the subscription or its messages.
        string source = $"i:{topic}/{hint}.crashed";
        await CountAsync($"""
            INSERT INTO foundatio.message_subscriptions (source, topic, name, expires_at, created_at) VALUES (N'{source}', N'{topic}', N'{hint}.crashed', DATEADD(second, -1, SYSUTCDATETIME()), SYSUTCDATETIME());
            INSERT INTO foundatio.messages (source, message_id, body, enqueued_at, due_at, delivery_count) VALUES (N'{source}', N'orphan', 0x00, SYSUTCDATETIME(), SYSUTCDATETIME(), 0);
            SELECT 0;
            """);

        // Act: a transport starts pruning when it is first used, here inside an ambient transaction that rolls back, which
        // the loop must not inherit.
        await using var transport = new SqlServerMessageTransport(ConnectionString, CreateOptions());
        using (new System.Transactions.TransactionScope(System.Transactions.TransactionScopeAsyncFlowOption.Enabled))
            await ((IMessageTransport)transport).SendAsync(MessageDestination.Queue("prune-trigger"), [Outgoing("trigger")], TestCancellationToken);

        // Assert
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        while (await CountAsync($"SELECT COUNT(*) FROM foundatio.message_subscriptions WHERE source LIKE N'i:{topic}/{hint}.%'") > 0
            || await CountAsync($"SELECT COUNT(*) FROM foundatio.message_deduplication WHERE deduplication_id = N'{deduplicationId}'") > 0)
        {
            Assert.True(DateTime.UtcNow < deadline, "The lapsed subscription or the expired deduplication id was not removed.");
            await Task.Delay(100, TestCancellationToken);
        }

        Assert.Equal(0, await CountAsync($"SELECT COUNT(*) FROM foundatio.messages WHERE source LIKE N'i:{topic}/{hint}.%'"));
    }

    private async Task<int> CountAsync(string sql)
    {
        await using var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync(TestCancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return (int)(await command.ExecuteScalarAsync(TestCancellationToken))!;
    }

    private async Task LapseAsync(string nameHint)
    {
        await using var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync(TestCancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE foundatio.message_subscriptions SET expires_at = DATEADD(second, -1, SYSUTCDATETIME()) WHERE source LIKE N'i:%/' + @hint + N'.%'";
        command.Parameters.AddWithValue("@hint", nameHint);
        await command.ExecuteNonQueryAsync(TestCancellationToken);
    }

    private async Task<int> CountSubscriptionsAsync(string topic)
    {
        await using var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync(TestCancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM foundatio.message_subscriptions WHERE topic = @topic AND (expires_at IS NULL OR expires_at > SYSUTCDATETIME())";
        command.Parameters.AddWithValue("@topic", topic);
        return (int)(await command.ExecuteScalarAsync(TestCancellationToken))!;
    }

    private async Task<string[]> ReceiveIdsAsync(IMessageReceiver receiver, string last)
    {
        var ids = new System.Collections.Generic.List<string>();
        var deadline = DateTime.UtcNow + DeliveryTimeout;
        while (!ids.Contains(last) && DateTime.UtcNow < deadline)
        {
            foreach (var message in await receiver.ReceiveAsync(10, TimeSpan.FromSeconds(1), TestCancellationToken))
            {
                ids.Add(message.MessageId);
                await receiver.CompleteAsync(message, TestCancellationToken);
            }
        }

        return ids.ToArray();
    }

    private static OutgoingMessage Outgoing(string id) => new() { MessageId = id, Body = Encoding.UTF8.GetBytes(id) };
}
