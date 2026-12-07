using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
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
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace Foundatio.Tests.Messaging;

/// <summary>
/// The conformance suite every transactional outbox must pass: an <see cref="IOutboxStore"/> with the
/// <see cref="TransactionalScope"/> that stores messages and job enqueues in the application's unit of work. Derive from
/// it and implement <see cref="AddOutbox"/>, <see cref="BeginAsync"/> and <see cref="ResetAsync"/>.
/// </summary>
/// <remarks>
/// Each test starts one or more hosts on a shared in-memory transport that records what the dispatcher sends, against
/// the outbox's database, which <see cref="ResetAsync"/> empties first. Tests of one class run one at a time; give
/// each derived class its own database. Tests that wait for a lease or retry delay to end poll the store, so a
/// database whose clock is a few seconds off the test machine's still passes.
/// </remarks>
/// <example>
/// <code>
/// public class SqliteOutboxTests(ITestOutputHelper output) : OutboxTestsBase(output)
/// {
///     protected override void AddOutbox(FoundatioMessagingBuilder messaging, Action&lt;OutboxOptions&gt; configure)
///     {
///         messaging.Services.AddDbContext&lt;TestDbContext&gt;(o => o.UseSqlite(connectionString));
///         messaging.UseOutbox&lt;TestDbContext&gt;(configure);
///     }
///     ...
/// }
/// </code>
/// </example>
[Experimental(ProviderApi.DiagnosticId, UrlFormat = ProviderApi.UrlFormat)]
public abstract class OutboxTestsBase : TestWithLoggingBase
{
    /// <summary>Creates the suite, logging to <paramref name="output"/>.</summary>
    protected OutboxTestsBase(ITestOutputHelper output) : base(output)
    {
    }

    /// <summary>How long tests wait for the dispatcher, or for a lease or retry delay to end on the store's clock.</summary>
    protected virtual TimeSpan Timeout => TimeSpan.FromSeconds(20);

    /// <summary>Adds the outbox under test and what it needs, such as its DbContext, passing <paramref name="configure"/> to <see cref="FoundatioMessagingBuilder.UseOutbox"/>.</summary>
    protected abstract void AddOutbox(FoundatioMessagingBuilder messaging, Action<OutboxOptions> configure);

    /// <summary>
    /// Begins a unit of work of the host <paramref name="services"/> belong to, in a database transaction when
    /// <paramref name="transaction"/> is true; what is sent and enqueued in its <see cref="OutboxUnitOfWork.BeginScope"/>
    /// is staged in it.
    /// </summary>
    protected abstract Task<OutboxUnitOfWork> BeginAsync(IServiceProvider services, bool transaction);

    /// <summary>Creates the outbox's table if needed and deletes every message in it.</summary>
    protected abstract Task ResetAsync(IServiceProvider services);

    /// <summary>A save outside a transaction sends each message as it was staged: its id, destination, headers, correlation id, delivery time and group key.</summary>
    [Fact]
    public virtual async Task Save_SendsEachMessageAsStaged()
    {
        await using var host = await StartHostAsync();
        var deliverAt = DateTimeOffset.UtcNow.AddHours(1);

        await using (var work = await BeginAsync(host.Services, transaction: false))
        {
            string sendId = await work.Messages.SendAsync(new OutboxCommand { Value = 1 }, new SendOptions
            {
                MessageId = "command-1",
                CorrelationId = "correlation-1",
                GroupKey = "group-1",
                DeliverAt = deliverAt,
                Headers = new Dictionary<string, string> { ["tenant"] = "acme" }
            }, TestCancellationToken);
            string publishId = await work.Messages.PublishAsync(new OutboxEvent { Value = 2 }, cancellationToken: TestCancellationToken);
            Assert.Equal("command-1", sendId);

            await work.SaveAsync();

            var sent = await host.Transport.WaitForSendsAsync(2, Timeout, TestCancellationToken);
            var command = Assert.Single(sent, s => s.Destination.Kind == MessageDestinationKind.Queue);
            Assert.Equal("command-1", command.Message.MessageId);
            Assert.Equal("correlation-1", command.Message.Headers[KnownHeaders.CorrelationId]);
            Assert.Equal("acme", command.Message.Headers["tenant"]);
            Assert.Equal("group-1", command.Message.GroupKey);
            Assert.NotNull(command.Message.DeliverAt);
            Assert.True(Math.Abs((command.Message.DeliverAt.Value - deliverAt).TotalMilliseconds) < 5, $"DeliverAt {command.Message.DeliverAt:O} is not {deliverAt:O}");
            Assert.Equal(1, host.Deserialize<OutboxCommand>(command.Message).Value);

            var @event = Assert.Single(sent, s => s.Destination.Kind == MessageDestinationKind.Topic);
            Assert.Equal(publishId, @event.Message.MessageId);
            Assert.Equal(2, host.Deserialize<OutboxEvent>(@event.Message).Value);
            Assert.Equal(host.Route<OutboxEvent>().Topic, @event.Destination.Name);
        }

        await WaitForEmptyAsync(host);
    }

    /// <summary>The trace context of the span the message was staged in is the one it is sent with.</summary>
    [Fact]
    public virtual async Task Save_SendsTheTraceContextOfTheStagingSpan()
    {
        await using var host = await StartHostAsync();
        using var listener = new ActivityListener { ShouldListenTo = _ => true, Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded };
        ActivitySource.AddActivityListener(listener);
        using var source = new ActivitySource("Foundatio.Tests.Outbox");
        string traceId;

        await using (var work = await BeginAsync(host.Services, transaction: false))
        {
            using (var request = source.StartActivity("request"))
            {
                traceId = request!.TraceId.ToString();
                await work.Messages.SendAsync(new OutboxCommand { Value = 1 }, cancellationToken: TestCancellationToken);
            }

            await work.SaveAsync();
        }

        var sent = Assert.Single(await host.Transport.WaitForSendsAsync(1, Timeout, TestCancellationToken));
        Assert.Contains(traceId, sent.Message.Headers[KnownHeaders.TraceParent]);
    }

    /// <summary>Messages saved in a transaction are sent only once it commits.</summary>
    [Fact]
    public virtual async Task SaveInTransaction_SendsOnlyAfterCommit()
    {
        await using var host = await StartHostAsync();
        await using var work = await BeginAsync(host.Services, transaction: true);
        await work.Messages.SendAsync(new OutboxCommand { Value = 1 }, cancellationToken: TestCancellationToken);
        await work.SaveAsync();

        await Task.Delay(PollInterval * 3, TestCancellationToken);
        Assert.Empty(host.Transport.Sends);

        await work.CommitAsync();

        Assert.Single(await host.Transport.WaitForSendsAsync(1, Timeout, TestCancellationToken));
    }

    /// <summary>Messages saved in a transaction that rolls back are never sent.</summary>
    [Fact]
    public virtual async Task Rollback_SendsNothing()
    {
        await using var host = await StartHostAsync();
        await using (var work = await BeginAsync(host.Services, transaction: true))
        {
            await work.Messages.SendAsync(new OutboxCommand { Value = 1 }, cancellationToken: TestCancellationToken);
            await work.Messages.PublishAsync(new OutboxEvent { Value = 2 }, cancellationToken: TestCancellationToken);
            await work.SaveAsync();
            await work.RollbackAsync();
        }

        await Task.Delay(PollInterval * 3, TestCancellationToken);
        Assert.Empty(host.Transport.Sends);
        Assert.Equal(0, (await host.Store.GetStatsAsync(TestCancellationToken)).Pending);
    }

    /// <summary>Messages of a unit of work that is never saved are never sent.</summary>
    [Fact]
    public virtual async Task NoSave_SendsNothing()
    {
        await using var host = await StartHostAsync();
        await using (var work = await BeginAsync(host.Services, transaction: false))
            await work.Messages.SendAsync(new OutboxCommand { Value = 1 }, cancellationToken: TestCancellationToken);

        await Task.Delay(PollInterval * 3, TestCancellationToken);
        Assert.Empty(host.Transport.Sends);
    }

    /// <summary>Every message of a batch is staged and sent with the id its selector gave it.</summary>
    [Fact]
    public virtual async Task Batches_SendEveryMessage()
    {
        await using var host = await StartHostAsync();
        await using (var work = await BeginAsync(host.Services, transaction: false))
        {
            var commands = Enumerable.Range(1, 10).Select(i => new OutboxCommand { Value = i }).ToList();
            var ids = await work.Messages.SendBatchAsync(commands, c => new MessageKeys { MessageId = $"command-{c.Value}" }, cancellationToken: TestCancellationToken);
            await work.Messages.PublishBatchAsync(Enumerable.Range(1, 5).Select(i => new OutboxEvent { Value = i }), cancellationToken: TestCancellationToken);
            Assert.Equal(commands.Select(c => $"command-{c.Value}"), ids);
            await work.SaveAsync();
        }

        var sent = await host.Transport.WaitForSendsAsync(15, Timeout, TestCancellationToken);
        Assert.Equal(Enumerable.Range(1, 10).Select(i => $"command-{i}").Order(), sent.Where(s => s.Destination.Kind == MessageDestinationKind.Queue).Select(s => s.Message.MessageId).Order());
        Assert.Equal(5, sent.Count(s => s.Destination.Kind == MessageDestinationKind.Topic));
        await WaitForEmptyAsync(host);
    }

    /// <summary>A claim hides its messages until its lease ends; then they are claimed again, with the same ids and one more attempt.</summary>
    [Fact]
    public virtual async Task Claim_HidesMessagesUntilTheLeaseEnds()
    {
        await using var host = await StartHostAsync(dispatch: false);
        var ids = await StageAsync(host, 3);

        var claimed = await host.Store.ClaimAsync(10, TimeSpan.FromSeconds(2), TestCancellationToken);
        Assert.Equal(ids.Order(), claimed.Select(m => m.Id).Order());
        Assert.All(claimed, m => Assert.Equal(1, m.Attempts));
        Assert.Empty(await host.Store.ClaimAsync(10, TimeSpan.FromSeconds(2), TestCancellationToken));

        var reclaimed = await ClaimWhenDueAsync(host, 3);
        Assert.Equal(ids.Order(), reclaimed.Select(m => m.Id).Order());
        Assert.All(reclaimed, m => Assert.Equal(2, m.Attempts));
    }

    /// <summary>A claim returns at most the count asked for, and everything a claim returns reads back as it was staged.</summary>
    [Fact]
    public virtual async Task Claim_ReturnsAtMostMaxCountAsStaged()
    {
        await using var host = await StartHostAsync(dispatch: false);
        await StageAsync(host, 5);

        var first = await host.Store.ClaimAsync(2, TimeSpan.FromMinutes(1), TestCancellationToken);
        Assert.Equal(2, first.Count);
        var rest = await host.Store.ClaimAsync(10, TimeSpan.FromMinutes(1), TestCancellationToken);
        Assert.Equal(3, rest.Count);
        Assert.Empty(first.Select(m => m.Id).Intersect(rest.Select(m => m.Id)));

        var message = first[0];
        Assert.Equal(MessageDestination.Queue(host.Route<OutboxCommand>().Queue).ToString(), message.Destination);
        Assert.Equal(host.Route<OutboxCommand>().Name, message.MessageType);
        Assert.Equal(host.Route<OutboxCommand>().Name, message.Headers[KnownHeaders.MessageType]);
        Assert.InRange(host.Deserialize<OutboxCommand>(message.Body).Value, 1, 5);
        Assert.True(Math.Abs((DateTimeOffset.UtcNow - message.CreatedAt).TotalMinutes) < 1, $"CreatedAt {message.CreatedAt:O} is not now");
    }

    /// <summary>Concurrent claims, as from dispatchers in several processes, claim each message once.</summary>
    [Fact]
    public virtual async Task Claim_Concurrently_ClaimsEachMessageOnce()
    {
        await using var host = await StartHostAsync(dispatch: false);
        var ids = await StageAsync(host, 200, perSave: 20);

        var claimed = new ConcurrentBag<string>();
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
        {
            while (true)
            {
                var batch = await host.Store.ClaimAsync(7, TimeSpan.FromMinutes(1), TestCancellationToken);
                if (batch.Count == 0)
                    return;

                foreach (var message in batch)
                    claimed.Add(message.Id);
            }
        }, TestCancellationToken)));

        Assert.Equal(200, claimed.Count);
        Assert.Equal(ids.Order(), claimed.Order());
    }

    /// <summary>A retried message is hidden for its delay, then claimed again; completing removes messages, and unknown ids are ignored.</summary>
    [Fact]
    public virtual async Task RetryAndComplete_SettleClaimedMessages()
    {
        await using var host = await StartHostAsync(dispatch: false);
        var ids = await StageAsync(host, 2);
        var claimed = await host.Store.ClaimAsync(10, TimeSpan.FromMinutes(1), TestCancellationToken);
        Assert.Equal(2, claimed.Count);

        await host.Store.RetryAsync(ids[0], TimeSpan.FromSeconds(1), "Boom", TestCancellationToken);
        await host.Store.CompleteAsync([ids[1], "unknown"], TestCancellationToken);
        Assert.Empty(await host.Store.ClaimAsync(10, TimeSpan.FromMinutes(1), TestCancellationToken));

        var retried = Assert.Single(await ClaimWhenDueAsync(host, 1));
        Assert.Equal(ids[0], retried.Id);
        Assert.Equal(2, retried.Attempts);

        await host.Store.CompleteAsync([ids[0]], TestCancellationToken);
        Assert.Equal(new OutboxStats(), await host.Store.GetStatsAsync(TestCancellationToken));
    }

    /// <summary>A parked message is kept and counted, but never claimed again.</summary>
    [Fact]
    public virtual async Task Park_KeepsTheMessageWithoutClaimingIt()
    {
        await using var host = await StartHostAsync(dispatch: false);
        var ids = await StageAsync(host, 2);
        await host.Store.ClaimAsync(10, TimeSpan.FromSeconds(1), TestCancellationToken);

        await host.Store.ParkAsync(ids[0], "Too large", TestCancellationToken);

        Assert.Equal(ids[1], Assert.Single(await ClaimWhenDueAsync(host, 1)).Id);
        await Task.Delay(TimeSpan.FromSeconds(2), TestCancellationToken);
        Assert.Empty(await host.Store.ClaimAsync(10, TimeSpan.FromSeconds(1), TestCancellationToken));
        var stats = await host.Store.GetStatsAsync(TestCancellationToken);
        Assert.Equal(1, stats.Parked);
        Assert.Equal(1, stats.Pending);
    }

    /// <summary>Stats count pending messages and the oldest one's creation time.</summary>
    [Fact]
    public virtual async Task Stats_CountPendingMessages()
    {
        await using var host = await StartHostAsync(dispatch: false);
        Assert.Equal(new OutboxStats(), await host.Store.GetStatsAsync(TestCancellationToken));
        var before = DateTimeOffset.UtcNow;

        await StageAsync(host, 3);

        var stats = await host.Store.GetStatsAsync(TestCancellationToken);
        Assert.Equal(3, stats.Pending);
        Assert.Equal(0, stats.Parked);
        Assert.NotNull(stats.OldestPendingAt);
        Assert.InRange(stats.OldestPendingAt.Value, before.AddSeconds(-5), DateTimeOffset.UtcNow.AddSeconds(5));
    }

    /// <summary>A send the transport fails is retried after a backoff, with the same message id.</summary>
    [Fact]
    public virtual async Task Dispatch_WhenTheSendFails_RetriesWithTheSameId()
    {
        await using var host = await StartHostAsync();
        host.Transport.FailNextSends(1, () => new MessageBusException("Broker unavailable"));

        var id = Assert.Single(await StageAsync(host, 1));

        var sent = await host.Transport.WaitForSendsAsync(1, Timeout, TestCancellationToken);
        Assert.Equal(id, Assert.Single(sent).Message.MessageId);
        Assert.Equal(2, host.Transport.Attempts);
        await WaitForEmptyAsync(host);
    }

    /// <summary>A message the transport can never take is parked, and the rest of its batch is still sent.</summary>
    [Fact]
    public virtual async Task Dispatch_WhenAMessageCanNeverBeSent_ParksOnlyThatMessage()
    {
        await using var host = await StartHostAsync(dispatch: false);
        var ids = await StageAsync(host, 3);
        host.Transport.Reject(ids[1], () => new MessageTooLargeException("Too large") { Size = 2, Limit = 1 });

        Assert.Equal(3, await host.DispatchOnceAsync(TestCancellationToken));

        Assert.Equal(new[] { ids[0], ids[2] }.Order(), host.Transport.Sends.Select(s => s.Message.MessageId).Order());
        var stats = await host.Store.GetStatsAsync(TestCancellationToken);
        Assert.Equal(0, stats.Pending);
        Assert.Equal(1, stats.Parked);
    }

    /// <summary>
    /// A dispatcher that crashes after sending, before it completes the message, leaves it claimed; once the claim ends
    /// another dispatcher sends it again with the same id.
    /// </summary>
    [Fact]
    public virtual async Task Dispatch_WhenTheDispatcherCrashesAfterSending_ResendsWithTheSameId()
    {
        await using var host = await StartHostAsync(dispatch: false, configure: o => o.LeaseDuration = TimeSpan.FromSeconds(1));
        var id = Assert.Single(await StageAsync(host, 1));
        var crashing = host.CreateDispatcher(new CompleteFailsStore(host.Store));

        await Assert.ThrowsAsync<InvalidOperationException>(() => crashing.DispatchBatchAsync(TestCancellationToken));
        Assert.Equal(id, Assert.Single(host.Transport.Sends).Message.MessageId);
        Assert.Equal(1, (await host.Store.GetStatsAsync(TestCancellationToken)).Pending);

        var deadline = DateTimeOffset.UtcNow + Timeout;
        while (await host.DispatchOnceAsync(TestCancellationToken) == 0)
        {
            Assert.True(DateTimeOffset.UtcNow < deadline, "The crashed dispatcher's claim did not end.");
            await Task.Delay(100, TestCancellationToken);
        }

        Assert.Equal([id, id], host.Transport.Sends.Select(s => s.Message.MessageId));
        Assert.Equal(new OutboxStats(), await host.Store.GetStatsAsync(TestCancellationToken));
    }

    /// <summary>Dispatchers in several processes, sharing the database, send each message once.</summary>
    [Fact]
    public virtual async Task Dispatch_FromSeveralProcesses_SendsEachMessageOnce()
    {
        var transport = new RecordingTransport();
        await using var first = await StartHostAsync(transport: transport, configure: o => o.BatchSize = 10);
        await using var second = await StartHostAsync(transport: transport, configure: o => o.BatchSize = 10, reset: false);
        await using var third = await StartHostAsync(transport: transport, configure: o => o.BatchSize = 10, reset: false);

        var ids = await StageAsync(first, 300, perSave: 10);

        var sent = await transport.WaitForSendsAsync(300, Timeout, TestCancellationToken);
        await WaitForEmptyAsync(first);
        Assert.Equal(ids.Order(), transport.Sends.Select(s => s.Message.MessageId).Order());
        Assert.Equal(300, sent.Count);
    }

    /// <summary>A backlog of more than one batch is sent by several batches at once, each message once.</summary>
    [Fact]
    public virtual async Task Dispatch_OfABacklog_SendsSeveralBatchesAtOnce()
    {
        var transport = new RecordingTransport();
        await using (var staging = await StartHostAsync(dispatch: false, transport: transport))
        {
            await StageAsync(staging, 100, perSave: 20);
        }

        transport.SendDelay = TimeSpan.FromMilliseconds(100);
        await using var host = await StartHostAsync(transport: transport, configure: o => o.BatchSize = 10, reset: false);

        var sent = await transport.WaitForSendsAsync(100, Timeout, TestCancellationToken);
        await WaitForEmptyAsync(host);
        Assert.Equal(100, sent.Select(s => s.Message.MessageId).Distinct().Count());
        Assert.True(transport.MaxConcurrentSends > 1, $"At most {transport.MaxConcurrentSends} batch was sent at once.");
    }

    /// <summary>A completion of more ids than one database statement can take, most of them gone already, removes every one.</summary>
    [Fact]
    public virtual async Task Complete_WithThousandsOfIds_RemovesThemAll()
    {
        await using var host = await StartHostAsync(dispatch: false);
        var ids = await StageAsync(host, 2, perSave: 2);
        Assert.Equal(2, (await host.Store.ClaimAsync(10, TimeSpan.FromMinutes(1), TestCancellationToken)).Count);

        var completed = new List<string> { ids[0] };
        completed.AddRange(Enumerable.Range(0, 2500).Select(i => $"gone-{i}"));
        completed.Add(ids[1]);
        await host.Store.CompleteAsync(completed, TestCancellationToken);

        Assert.Equal(new OutboxStats(), await host.Store.GetStatsAsync(TestCancellationToken));
    }

    /// <summary>A job enqueued in the scope is created once the transaction commits, with what it was enqueued with.</summary>
    [Fact]
    public virtual async Task SaveWithAJob_CreatesTheJobAfterTheCommit()
    {
        await using var host = await StartHostAsync();
        var runAt = DateTimeOffset.UtcNow.AddHours(1);
        JobHandle immediate, scheduled;

        await using (var work = await BeginAsync(host.Services, transaction: true))
        {
            immediate = await work.EnqueueAsync(new OutboxJob { Value = 1 }, new EnqueueOptions
            {
                JobId = "job-1",
                CorrelationId = "correlation-1",
                ConcurrencyKey = "key-1",
                Headers = new Dictionary<string, string> { ["tenant"] = "acme" }
            });
            scheduled = await work.EnqueueAsync(new OutboxJob { Value = 2 }, new EnqueueOptions { RunAt = runAt });
            Assert.Equal("job-1", immediate.Id);

            await work.SaveAsync();
            Assert.Null(await host.JobStore.GetAsync("job-1", TestCancellationToken));
            await work.CommitAsync();
        }

        await WaitForEmptyAsync(host);
        var job = await host.JobStore.GetAsync(immediate.Id, TestCancellationToken);
        Assert.NotNull(job);
        Assert.Equal(JobNames.Of<OutboxJob>(), job.Name);
        Assert.Equal(JobState.Queued, job.State);
        Assert.Equal("correlation-1", job.CorrelationId);
        Assert.Equal("key-1", job.ConcurrencyKey);
        Assert.Equal("acme", job.Headers["tenant"]);
        Assert.Equal(1, host.Deserialize<OutboxJob>(job.Payload).Value);
        Assert.True(job.AvailableAt <= DateTimeOffset.UtcNow.AddSeconds(5));

        var later = await host.JobStore.GetAsync(scheduled.Id, TestCancellationToken);
        Assert.NotNull(later);
        Assert.True(Math.Abs((later.AvailableAt - runAt).TotalMilliseconds) < 5, $"AvailableAt {later.AvailableAt:O} is not {runAt:O}");
        Assert.Equal(later.AvailableAt, later.ScheduledFor);
        Assert.Equal(2, await host.JobStore.CountAsync(cancellationToken: TestCancellationToken));
    }

    /// <summary>A job enqueued in a transaction that rolls back is never created.</summary>
    [Fact]
    public virtual async Task RollbackWithAJob_CreatesNothing()
    {
        await using var host = await StartHostAsync();
        await using (var work = await BeginAsync(host.Services, transaction: true))
        {
            await work.EnqueueAsync(new OutboxJob { Value = 1 });
            await work.Messages.SendAsync(new OutboxCommand { Value = 1 }, cancellationToken: TestCancellationToken);
            await work.SaveAsync();
            await work.RollbackAsync();
        }

        await StageAsync(host, 1);
        await host.Transport.WaitForSendsAsync(1, Timeout, TestCancellationToken);
        await WaitForEmptyAsync(host);
        Assert.Equal(0, await host.JobStore.CountAsync(cancellationToken: TestCancellationToken));
        Assert.Single(host.Transport.Sends);
    }

    /// <summary>A message whose time to live ended before it was dispatched is dropped instead of sent.</summary>
    [Fact]
    public virtual async Task Dispatch_AfterTheTimeToLive_DropsTheMessage()
    {
        await using var host = await StartHostAsync(dispatch: false);
        await using (var work = await BeginAsync(host.Services, transaction: false))
        {
            await work.Messages.SendAsync(new OutboxCommand { Value = 1 }, new SendOptions { TimeToLive = TimeSpan.FromMilliseconds(1) }, TestCancellationToken);
            await work.SaveAsync();
        }

        await Task.Delay(50, TestCancellationToken);
        Assert.Equal(1, await host.DispatchOnceAsync(TestCancellationToken));

        Assert.Empty(host.Transport.Sends);
        Assert.Equal(new OutboxStats(), await host.Store.GetStatsAsync(TestCancellationToken));
    }

    /// <summary>The poll interval of the hosts the tests start.</summary>
    protected TimeSpan PollInterval { get; } = TimeSpan.FromMilliseconds(200);

    /// <summary>
    /// Starts a host on <paramref name="transport"/> (a new one by default) with the outbox under test, after
    /// <see cref="ResetAsync"/> when <paramref name="reset"/> is true. With <paramref name="dispatch"/> false its
    /// dispatcher doesn't run, so a test drives <see cref="OutboxTestHost.Store"/> or
    /// <see cref="OutboxTestHost.DispatchOnceAsync"/> itself.
    /// </summary>
    protected async Task<OutboxTestHost> StartHostAsync(bool dispatch = true, Action<OutboxOptions>? configure = null, RecordingTransport? transport = null, bool reset = true)
    {
        transport ??= new RecordingTransport();
        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(Log);
        services.AddSingleton(typeof(ILogger<>), typeof(Logger<>));
        var jobStore = new InMemoryJobStore();
        services.AddFoundatioJobs(j => j.UseStore(jobStore));
        services.AddFoundatioMessaging(m =>
        {
            m.UseTransport(transport).UseServiceName("outbox-tests").Configure(o => o.ShutdownTimeout = TimeSpan.FromSeconds(5));
            AddOutbox(m, o =>
            {
                o.PollInterval = PollInterval;
                configure?.Invoke(o);
            });
        });

        var provider = services.BuildServiceProvider();
        if (reset)
            await ResetAsync(provider);

        var hostedServices = provider.GetServices<IHostedService>().Where(s => (dispatch || s is not OutboxDispatcher) && s is not JobsHostedService).ToList();
        foreach (var hostedService in hostedServices)
            await hostedService.StartAsync(TestCancellationToken);

        return new OutboxTestHost(provider, hostedServices, transport, jobStore);
    }

    /// <summary>Stages <paramref name="count"/> commands, <paramref name="perSave"/> per save, and returns their ids.</summary>
    protected async Task<IReadOnlyList<string>> StageAsync(OutboxTestHost host, int count, int perSave = 1)
    {
        var ids = new List<string>(count);
        for (int start = 0; start < count; start += perSave)
        {
            await using var work = await BeginAsync(host.Services, transaction: false);
            for (int i = start; i < Math.Min(count, start + perSave); i++)
                ids.Add(await work.Messages.SendAsync(new OutboxCommand { Value = i + 1 }, cancellationToken: TestCancellationToken));

            await work.SaveAsync();
        }

        return ids;
    }

    /// <summary>Claims, with a short lease, until <paramref name="count"/> messages are due, as a lease or retry delay ends on the store's clock.</summary>
    protected async Task<IReadOnlyList<StagedMessage>> ClaimWhenDueAsync(OutboxTestHost host, int count)
    {
        var claimed = new List<StagedMessage>();
        var deadline = DateTimeOffset.UtcNow + Timeout;
        while (claimed.Count < count)
        {
            Assert.True(DateTimeOffset.UtcNow < deadline, $"Only {claimed.Count} of {count} messages became due within {Timeout}.");
            claimed.AddRange(await host.Store.ClaimAsync(count - claimed.Count, TimeSpan.FromMinutes(1), TestCancellationToken));
            if (claimed.Count < count)
                await Task.Delay(100, TestCancellationToken);
        }

        return claimed;
    }

    /// <summary>Waits until the outbox has no pending messages.</summary>
    protected async Task WaitForEmptyAsync(OutboxTestHost host)
    {
        var deadline = DateTimeOffset.UtcNow + Timeout;
        while ((await host.Store.GetStatsAsync(TestCancellationToken)).Pending > 0)
        {
            Assert.True(DateTimeOffset.UtcNow < deadline, $"The outbox still had pending messages after {Timeout}.");
            await Task.Delay(50, TestCancellationToken);
        }
    }

    private sealed class CompleteFailsStore(IOutboxStore inner) : IOutboxStore
    {
        public Task<IReadOnlyList<StagedMessage>> ClaimAsync(int maxCount, TimeSpan lease, CancellationToken cancellationToken = default) => inner.ClaimAsync(maxCount, lease, cancellationToken);
        public Task CompleteAsync(IReadOnlyCollection<string> ids, CancellationToken cancellationToken = default) => throw new InvalidOperationException("Simulated crash after sending");
        public Task RetryAsync(string id, TimeSpan delay, string error, CancellationToken cancellationToken = default) => inner.RetryAsync(id, delay, error, cancellationToken);
        public Task ParkAsync(string id, string error, CancellationToken cancellationToken = default) => inner.ParkAsync(id, error, cancellationToken);
        public Task<OutboxStats> GetStatsAsync(CancellationToken cancellationToken = default) => inner.GetStatsAsync(cancellationToken);
    }
}

/// <summary>A unit of work of the application under test: its database work and the outbox scope that stages in it.</summary>
[Experimental(ProviderApi.DiagnosticId, UrlFormat = ProviderApi.UrlFormat)]
public abstract class OutboxUnitOfWork : IAsyncDisposable
{
    private readonly IServiceProvider _services;

    /// <param name="services">The services of the host the unit of work belongs to.</param>
    protected OutboxUnitOfWork(IServiceProvider services)
    {
        _services = services;
        Messages = new ScopedMessageClient(services.GetRequiredService<IMessageClient>(), this);
    }

    /// <summary>Opens the outbox's <see cref="TransactionalScope"/> on this unit of work, as the application does.</summary>
    public abstract TransactionalScope BeginScope();

    /// <summary>The host's <see cref="IMessageClient"/>, each call made inside <see cref="BeginScope"/>.</summary>
    public IMessageClient Messages { get; }

    /// <summary>Enqueues a job with the host's <see cref="IJobClient"/> inside <see cref="BeginScope"/>.</summary>
    public async Task<JobHandle> EnqueueAsync<TArgs>(TArgs arguments, EnqueueOptions? options = null) where TArgs : class
    {
        using (BeginScope())
            return await _services.GetRequiredService<IJobClient>().EnqueueAsync(arguments, options);
    }

    /// <summary>Stores what was staged, committing it unless the unit of work has a transaction.</summary>
    public abstract Task SaveAsync();

    /// <summary>Commits the transaction.</summary>
    public abstract Task CommitAsync();

    /// <summary>Rolls the transaction back.</summary>
    public abstract Task RollbackAsync();

    /// <inheritdoc />
    public abstract ValueTask DisposeAsync();

    private sealed class ScopedMessageClient(IMessageClient inner, OutboxUnitOfWork work) : MessageClientDecorator(inner)
    {
        public override async Task<string> SendAsync<T>(T message, SendOptions? options = null, CancellationToken cancellationToken = default)
        {
            using (work.BeginScope())
                return await base.SendAsync(message, options, cancellationToken);
        }

        public override async Task<IReadOnlyList<string>> SendBatchAsync<T>(IEnumerable<T> messages, Func<T, MessageKeys>? keys, SendOptions? options = null, CancellationToken cancellationToken = default)
        {
            using (work.BeginScope())
                return await base.SendBatchAsync(messages, keys, options, cancellationToken);
        }

        public override async Task<string> PublishAsync<T>(T message, PublishOptions? options = null, CancellationToken cancellationToken = default)
        {
            using (work.BeginScope())
                return await base.PublishAsync(message, options, cancellationToken);
        }

        public override async Task<IReadOnlyList<string>> PublishBatchAsync<T>(IEnumerable<T> messages, Func<T, MessageKeys>? keys, PublishOptions? options = null, CancellationToken cancellationToken = default)
        {
            using (work.BeginScope())
                return await base.PublishBatchAsync(messages, keys, options, cancellationToken);
        }
    }
}

/// <summary>A host started by <see cref="OutboxTestsBase"/>.</summary>
[Experimental(ProviderApi.DiagnosticId, UrlFormat = ProviderApi.UrlFormat)]
public sealed class OutboxTestHost : IAsyncDisposable
{
    private readonly ServiceProvider _services;
    private readonly IReadOnlyList<IHostedService> _hostedServices;

    internal OutboxTestHost(ServiceProvider services, IReadOnlyList<IHostedService> hostedServices, RecordingTransport transport, InMemoryJobStore jobStore)
    {
        _services = services;
        _hostedServices = hostedServices;
        Transport = transport;
        JobStore = jobStore;
    }

    /// <summary>The host's service provider.</summary>
    public IServiceProvider Services => _services;

    /// <summary>The transport the host's dispatcher sends to, which records every send.</summary>
    public RecordingTransport Transport { get; }

    /// <summary>The outbox store under test.</summary>
    public IOutboxStore Store => Dispatcher.Store;

    /// <summary>The job store the dispatcher creates staged jobs in. The host runs no jobs.</summary>
    public IJobStore JobStore { get; }

    internal OutboxDispatcher Dispatcher => _services.GetRequiredService<OutboxDispatcher>();

    /// <summary>Claims one batch and sends it as the host's dispatcher does, for a host started without dispatching; returns how many messages it claimed.</summary>
    public Task<int> DispatchOnceAsync(CancellationToken cancellationToken = default) => Dispatcher.DispatchBatchAsync(cancellationToken);

    /// <summary>A dispatcher of this host's outbox that settles through <paramref name="store"/>.</summary>
    internal OutboxDispatcher CreateDispatcher(IOutboxStore store)
        => new(store, _services.GetRequiredService<MessagingRuntime>(), _services.GetRequiredService<IOptions<OutboxOptions>>().Value, null, _services);

    /// <summary>The route of message type <typeparamref name="T"/>.</summary>
    internal MessageRoute Route<T>() => _services.GetRequiredService<MessagingRuntime>().Types.GetRoute(typeof(T));

    /// <summary>Deserializes a sent message's body.</summary>
    public T Deserialize<T>(OutgoingMessage message) => Deserialize<T>(message.Body);

    /// <summary>Deserializes a message body.</summary>
    public T Deserialize<T>(ReadOnlyMemory<byte> body) => (T)Foundatio.Serializer.SerializerExtensions.Deserialize(_services.GetRequiredService<MessagingRuntime>().Serializer, body, typeof(T))!;

    /// <summary>Stops the host, allowing up to 10 seconds, and disposes its services.</summary>
    public async ValueTask DisposeAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        foreach (var hostedService in _hostedServices.Reverse())
            await hostedService.StopAsync(timeout.Token);

        await _services.DisposeAsync();
    }
}

/// <summary>An in-memory transport that records every send, and fails the ones a test asks it to.</summary>
[Experimental(ProviderApi.DiagnosticId, UrlFormat = ProviderApi.UrlFormat)]
public sealed class RecordingTransport : IMessageTransport
{
    private readonly IMessageTransport _inner = new InMemoryMessageTransport();
    private readonly object _lock = new();
    private readonly List<(MessageDestination Destination, OutgoingMessage Message)> _sends = [];
    private readonly Dictionary<string, Func<Exception>> _rejected = new(StringComparer.Ordinal);
    private Func<Exception>? _failure;
    private int _failuresLeft;
    private int _attempts;
    private int _sending;
    private int _maxConcurrentSends;

    /// <inheritdoc />
    public TransportCapabilities Capabilities => _inner.Capabilities;

    /// <summary>Every message the transport accepted, in order.</summary>
    public IReadOnlyList<(MessageDestination Destination, OutgoingMessage Message)> Sends
    {
        get
        {
            lock (_lock)
                return _sends.ToList();
        }
    }

    /// <summary>How many sends were attempted, including failed ones.</summary>
    public int Attempts => Volatile.Read(ref _attempts);

    /// <summary>Fails the next <paramref name="count"/> sends with <paramref name="failure"/>'s exception.</summary>
    public void FailNextSends(int count, Func<Exception> failure)
    {
        lock (_lock)
        {
            _failuresLeft = count;
            _failure = failure;
        }
    }

    /// <summary>Fails every send that includes message <paramref name="messageId"/> with <paramref name="failure"/>'s exception.</summary>
    public void Reject(string messageId, Func<Exception> failure)
    {
        lock (_lock)
            _rejected[messageId] = failure;
    }

    /// <summary>Stops failing the sends <see cref="Reject"/> named.</summary>
    public void ClearRejections()
    {
        lock (_lock)
            _rejected.Clear();
    }

    /// <summary>Waits until at least <paramref name="count"/> messages were accepted, and returns them all.</summary>
    public async Task<IReadOnlyList<(MessageDestination Destination, OutgoingMessage Message)>> WaitForSendsAsync(int count, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (true)
        {
            var sends = Sends;
            if (sends.Count >= count)
                return sends;

            if (DateTimeOffset.UtcNow >= deadline)
                throw new TimeoutException($"Only {sends.Count} of {count} messages were sent within {timeout}.");

            await Task.Delay(20, cancellationToken);
        }
    }

    /// <inheritdoc />
    public Task SendAsync(MessageDestination destination, IReadOnlyList<OutgoingMessage> messages, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _attempts);
        lock (_lock)
        {
            foreach (var message in messages)
            {
                if (_rejected.TryGetValue(message.MessageId, out var reject))
                    throw reject();
            }

            if (_failuresLeft > 0)
            {
                _failuresLeft--;
                throw _failure!();
            }

            foreach (var message in messages)
                _sends.Add((destination, message));
        }

        return SendDelay > TimeSpan.Zero ? SendSlowlyAsync(destination, messages, cancellationToken) : _inner.SendAsync(destination, messages, cancellationToken);
    }

    /// <summary>How long each send takes, so tests can see sends overlap; zero by default.</summary>
    public TimeSpan SendDelay { get; set; }

    /// <summary>The most sends that were in flight at once.</summary>
    public int MaxConcurrentSends => Volatile.Read(ref _maxConcurrentSends);

    private async Task SendSlowlyAsync(MessageDestination destination, IReadOnlyList<OutgoingMessage> messages, CancellationToken cancellationToken)
    {
        int sending = Interlocked.Increment(ref _sending);
        int max;
        while (sending > (max = Volatile.Read(ref _maxConcurrentSends)) && Interlocked.CompareExchange(ref _maxConcurrentSends, sending, max) != max)
        {
        }

        try
        {
            await Task.Delay(SendDelay, cancellationToken);
            await _inner.SendAsync(destination, messages, cancellationToken);
        }
        finally
        {
            Interlocked.Decrement(ref _sending);
        }
    }

    /// <inheritdoc />
    public Task<IMessageReceiver> CreateReceiverAsync(MessageSource source, ReceiverOptions options, CancellationToken cancellationToken = default) => _inner.CreateReceiverAsync(source, options, cancellationToken);

    /// <inheritdoc />
    public Task DeleteAsync(MessageSource source, CancellationToken cancellationToken = default) => _inner.DeleteAsync(source, cancellationToken);

    /// <inheritdoc />
    public Task EnsureSubscriptionAsync(MessageSource subscription, CancellationToken cancellationToken = default) => _inner.EnsureSubscriptionAsync(subscription, cancellationToken);

    /// <inheritdoc />
    public Task<MessageSourceStats?> GetStatsAsync(MessageSource source, CancellationToken cancellationToken = default) => _inner.GetStatsAsync(source, cancellationToken);

    /// <inheritdoc />
    public ValueTask DisposeAsync() => _inner.DisposeAsync();
}

/// <summary>A command the outbox suite sends.</summary>
public sealed record OutboxCommand
{
    /// <summary>Tells messages apart.</summary>
    public int Value { get; init; }
}

/// <summary>The arguments of a job the outbox suite enqueues.</summary>
public sealed record OutboxJob
{
    /// <summary>Tells jobs apart.</summary>
    public int Value { get; init; }
}

/// <summary>An event the outbox suite publishes.</summary>
public sealed record OutboxEvent
{
    /// <summary>Tells messages apart.</summary>
    public int Value { get; init; }
}
