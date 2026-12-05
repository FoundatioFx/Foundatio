using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Foundatio.Jobs;
using Foundatio.Jobs.Store;
using Foundatio.Messaging;
using Foundatio.Messaging.Outbox;
using Foundatio.Messaging.Transport;
using Foundatio.Xunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Foundatio.Tests.Messaging;

/// <summary>Sends, publishes and job enqueues in an open <see cref="TransactionalScope"/> join its transaction, wait for its commit, or throw.</summary>
public class TransactionalScopeTests(ITestOutputHelper output) : TestWithLoggingBase(output)
{
    [Fact]
    public async Task SendAndPublish_InAScopeThatReportsItsOutcome_OnTheInMemoryTransport_GoOutOnlyWhenItCommits()
    {
        // Arrange
        await using var transport = new InMemoryMessageTransport();
        await using var host = await MessagingTestHost.StartAsync(transport, Log, "scope", m => { });
        var queue = await ReceiverAsync(transport, MessageSource.Queue(Route<ScopeCommand>(host).Queue));

        // Act
        using (var transaction = new TestTransaction())
        {
            await host.Client.SendAsync(new ScopeCommand(1), cancellationToken: TestCancellationToken);
            Assert.Empty(await queue.ReceiveAsync(10, TimeSpan.FromMilliseconds(100), TestCancellationToken));
            await transaction.CommitAsync();
        }

        using (new TestTransaction())
            await host.Client.SendAsync(new ScopeCommand(2), cancellationToken: TestCancellationToken);

        using (var transaction = new TestTransaction())
        {
            await host.Client.SendBatchAsync([new ScopeCommand(3), new ScopeCommand(4)], cancellationToken: TestCancellationToken);
            transaction.Rollback();
        }

        // Assert
        var received = await queue.ReceiveAsync(10, TimeSpan.FromSeconds(1), TestCancellationToken);
        Assert.Equal([1], received.Select(m => Deserialize<ScopeCommand>(host, m.Body).Value));
    }

    [Fact]
    public async Task Send_InAScopeThatDoesNotReportItsOutcome_OnTheInMemoryTransport_Throws()
    {
        await using var transport = new InMemoryMessageTransport();
        await using var host = await MessagingTestHost.StartAsync(transport, Log, "scope", m => { });

        using var scope = new TestTransaction(reportsOutcome: false);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => host.Client.SendAsync(new ScopeCommand(1), cancellationToken: TestCancellationToken));

        Assert.Contains("reports when it commits", ex.Message);
    }

    [Fact]
    public async Task Publish_InAScope_OnATopicTransportThatCantJoin_ThrowsAndSendsNothing()
    {
        // Arrange: commands on a transport that joins the transaction, events on one that doesn't (ForTopics).
        await using var queues = new JoiningTransport();
        await using var topics = new OtherTransport();
        await using var host = await MessagingTestHost.StartAsync(queues, Log, "scope", m => m.ForTopics(t => t.UseTransport(topics)));

        // Act
        using var scope = new TestTransaction();
        await host.Client.SendAsync(new ScopeCommand(1), cancellationToken: TestCancellationToken);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => host.Client.PublishAsync(new ScopeEvent(1), cancellationToken: TestCancellationToken));

        // Assert
        Assert.Contains("doesn't join its transaction", ex.Message);
        Assert.Contains(nameof(ScopeEvent), ex.Message);
        Assert.Single(queues.Sends);
        Assert.Empty(topics.Sends);
    }

    [Fact]
    public async Task Send_InAScope_OnATransportThatJoins_SendsAtOnce()
    {
        await using var transport = new JoiningTransport();
        await using var host = await MessagingTestHost.StartAsync(transport, Log, "scope", m => { });

        using (new TestTransaction(reportsOutcome: false))
            await host.Client.SendAsync(new ScopeCommand(1), cancellationToken: TestCancellationToken);

        Assert.Single(transport.Sends);
    }

    [Fact]
    public async Task Send_InASuppressedScope_SendsAtOnce()
    {
        await using var transport = new OtherTransport();
        await using var host = await MessagingTestHost.StartAsync(transport, Log, "scope", m => { });

        using (new TestTransaction())
        using (TransactionalScope.Suppress())
        {
            Assert.Null(TransactionalScope.Current);
            await host.Client.SendAsync(new ScopeCommand(1), cancellationToken: TestCancellationToken);
        }

        Assert.Single(transport.Sends);
    }

    [Fact]
    public async Task LegacyBusPublish_InAScope_IsSentAtOnce()
    {
        await using var transport = new InMemoryMessageTransport();
        await using var host = await MessagingTestHost.StartAsync(transport, Log, "scope", m => m.AddLegacyMessageBus());
        var bus = host.Services.GetRequiredService<IMessageBus>();
        var received = new TaskCompletionSource<ScopeEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        await bus.SubscribeAsync<ScopeEvent>(e => received.TrySetResult(e), TestCancellationToken);

        using (new TestTransaction())
            await bus.PublishAsync(new ScopeEvent(7), cancellationToken: TestCancellationToken);

        Assert.Equal(7, (await received.Task.WaitAsync(TimeSpan.FromSeconds(10), TestCancellationToken)).Value);
    }

    [Fact]
    public async Task Current_AfterTheScopeEnds_IsNullInWorkItStarted()
    {
        Task<TransactionalScope?> later;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using (var scope = new TestTransaction())
        {
            Assert.Same(scope, TransactionalScope.Current);
            later = Task.Run(async () =>
            {
                await release.Task;
                return TransactionalScope.Current;
            }, TestCancellationToken);
        }

        Assert.Null(TransactionalScope.Current);
        release.SetResult();
        Assert.Null(await later);
    }

    [Fact]
    public async Task Enqueue_InAScopeThatReportsItsOutcome_OnTheInMemoryJobStore_CreatesTheJobOnlyWhenItCommits()
    {
        // Arrange
        await using var host = await JobsHostAsync(new InMemoryJobStore());
        var jobs = host.Services.GetRequiredService<IJobClient>();

        // Act
        JobHandle committed, rolledBack;
        using (var transaction = new TestTransaction())
        {
            committed = await jobs.EnqueueAsync(new ScopeJob(1), cancellationToken: TestCancellationToken);
            Assert.Null(await committed.GetAsync(TestCancellationToken));
            await transaction.CommitAsync();
        }

        using (new TestTransaction())
            rolledBack = await jobs.EnqueueAsync(new ScopeJob(2), cancellationToken: TestCancellationToken);

        // Assert
        Assert.NotNull(await committed.GetAsync(TestCancellationToken));
        Assert.Null(await rolledBack.GetAsync(TestCancellationToken));
    }

    [Fact]
    public async Task Enqueue_InAScope_OnAJobStoreThatCantJoin_Throws()
    {
        await using var host = await JobsHostAsync(new OtherJobStore(new InMemoryJobStore()));
        var jobs = host.Services.GetRequiredService<IJobClient>();

        using var scope = new TestTransaction();
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => jobs.EnqueueAsync(new ScopeJob(1), cancellationToken: TestCancellationToken));

        Assert.Contains("OtherJobStore", ex.Message);
        Assert.Equal(0, await jobs.CountAsync(cancellationToken: TestCancellationToken));
    }

    [Fact]
    public async Task Enqueue_InAScope_OnAJobStoreThatJoins_ThroughADecorator_CreatesAtOnce()
    {
        await using var host = await JobsHostAsync(new OtherJobStore(new JoiningJobStore()));
        var jobs = host.Services.GetRequiredService<IJobClient>();

        using (new TestTransaction(reportsOutcome: false))
            await jobs.EnqueueAsync(new ScopeJob(1), cancellationToken: TestCancellationToken);

        Assert.Equal(1, await jobs.CountAsync(cancellationToken: TestCancellationToken));
    }

    [Fact]
    public async Task SendAndEnqueue_InAnOutboxScope_AreStagedAsTheDispatcherReadsThem()
    {
        // Arrange
        var outbox = new InMemoryOutboxStore();
        await using var transport = new OtherTransport();
        await using var host = await MessagingTestHost.StartAsync(transport, Log, "scope", m => m.UseOutbox(_ => outbox),
            s => s.AddFoundatioJobs(j => j.UseStore(new OtherJobStore(new InMemoryJobStore()))));
        var jobs = host.Services.GetRequiredService<IJobClient>();
        await using var work = new InMemoryUnitOfWork(host.Services, outbox, transaction: false);

        // Act: neither the transport nor the job store joins the transaction, but the outbox stages for both.
        JobHandle job;
        using (work.BeginScope())
        {
            await host.Client.SendAsync(new ScopeCommand(1), cancellationToken: TestCancellationToken);
            job = await jobs.EnqueueAsync(new ScopeJob(2), new EnqueueOptions { Delay = TimeSpan.FromMinutes(5), DeduplicationKey = "once" }, TestCancellationToken);
        }

        Assert.Empty(transport.Sends);
        await work.SaveAsync();

        // Assert
        Assert.Equal(new[] { "queue:" + Route<ScopeCommand>(host).Queue, "job:" + JobNames.Of<ScopeJob>() }.Order(), outbox.Committed.Select(m => m.Destination).Order());
        await WaitForAsync(async () => (await outbox.GetStatsAsync(TestCancellationToken)).Pending == 0);
        Assert.Single(transport.Sends);
        var details = await job.GetAsync(TestCancellationToken);
        Assert.NotNull(details);
        Assert.Equal(JobState.Queued, details.State);
        Assert.InRange(details.AvailableAt, DateTimeOffset.UtcNow.AddMinutes(4), DateTimeOffset.UtcNow.AddMinutes(6));
    }

    private static MessageRoute Route<T>(MessagingTestHost host) => host.Services.GetRequiredService<MessagingRuntime>().Types.GetRoute(typeof(T));

    private static T Deserialize<T>(MessagingTestHost host, ReadOnlyMemory<byte> body)
        => (T)Foundatio.Serializer.SerializerExtensions.Deserialize(host.Services.GetRequiredService<MessagingRuntime>().Serializer, body, typeof(T))!;

    private Task<MessagingTestHost> JobsHostAsync(IJobStore store)
        => MessagingTestHost.StartAsync(new InMemoryMessageTransport(), Log, "scope", m => { }, s => s.AddFoundatioJobs(j => j.UseStore(store)));

    private Task<IMessageReceiver> ReceiverAsync(IMessageTransport transport, MessageSource source)
        => transport.CreateReceiverAsync(source, new ReceiverOptions(), TestCancellationToken);

    private async Task WaitForAsync(Func<Task<bool>> condition)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
        while (!await condition())
        {
            Assert.True(DateTimeOffset.UtcNow < deadline, "The condition was not met within 10 seconds.");
            await Task.Delay(20, TestCancellationToken);
        }
    }

    public sealed record ScopeCommand(int Value);

    public sealed record ScopeEvent(int Value);

    public sealed record ScopeJob(int Value);

    /// <summary>An application transaction that reports its outcome, as SqlServerTransactionScope.Begin's does.</summary>
    private sealed class TestTransaction(bool reportsOutcome = true) : TransactionalScope(reportsOutcome)
    {
        public Task CommitAsync() => OnCommittedAsync();

        public void Rollback() => OnRolledBack();
    }

    /// <summary>A transport that isn't the in-memory one and doesn't join transactions, like Redis.</summary>
    private class OtherTransport : IMessageTransport
    {
        private readonly InMemoryMessageTransport _inner = new();
        private readonly List<OutgoingMessage> _sends = [];

        public IReadOnlyList<OutgoingMessage> Sends
        {
            get
            {
                lock (_sends)
                    return _sends.ToList();
            }
        }

        public TransportCapabilities Capabilities => _inner.Capabilities;

        public Task SendAsync(MessageDestination destination, IReadOnlyList<OutgoingMessage> messages, CancellationToken cancellationToken = default)
        {
            lock (_sends)
                _sends.AddRange(messages);

            return ((IMessageTransport)_inner).SendAsync(destination, messages, cancellationToken);
        }

        public Task<IMessageReceiver> CreateReceiverAsync(MessageSource source, ReceiverOptions options, CancellationToken cancellationToken = default)
            => ((IMessageTransport)_inner).CreateReceiverAsync(source, options, cancellationToken);

        public Task EnsureSubscriptionAsync(MessageSource subscription, CancellationToken cancellationToken = default)
            => ((IMessageTransport)_inner).EnsureSubscriptionAsync(subscription, cancellationToken);

        public Task DeleteAsync(MessageSource source, CancellationToken cancellationToken = default) => ((IMessageTransport)_inner).DeleteAsync(source, cancellationToken);

        public Task<MessageSourceStats?> GetStatsAsync(MessageSource source, CancellationToken cancellationToken = default) => ((IMessageTransport)_inner).GetStatsAsync(source, cancellationToken);

        public ValueTask DisposeAsync() => _inner.DisposeAsync();
    }

    /// <summary>A transport that writes in any scope's transaction, like SQL Server's in its scope.</summary>
    private sealed class JoiningTransport : OtherTransport, ITransactionalScopeParticipant
    {
        public bool CanJoin(TransactionalScope scope) => true;
    }

    private sealed class OtherJobStore(IJobStore inner) : JobStoreDecorator(inner);

    private sealed class JoiningJobStore() : JobStoreDecorator(new InMemoryJobStore())
    {
        public override bool CanJoin(TransactionalScope scope) => true;
    }
}
