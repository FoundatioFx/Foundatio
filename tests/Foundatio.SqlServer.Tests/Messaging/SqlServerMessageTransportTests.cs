using System;
using System.Text;
using System.Threading.Tasks;
using Foundatio.Messaging;
using Foundatio.Messaging.Transport;
using Foundatio.Tests.Messaging;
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
