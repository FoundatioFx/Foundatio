using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Foundatio.Jobs;
using Foundatio.Jobs.Store;
using Foundatio.Messaging;
using Foundatio.Messaging.Outbox;
using Foundatio.Messaging.Transport;
using Foundatio.Utility;
using Foundatio.Xunit;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Foundatio.Tests.Messaging;

/// <summary>The outbox suite on an in-memory store with units of work, so core's dispatcher and staging are proven without a database.</summary>
public class InMemoryOutboxTests(ITestOutputHelper output) : OutboxTestsBase(output)
{
    private readonly InMemoryOutboxStore _store = new();

    protected override void AddOutbox(FoundatioMessagingBuilder messaging, Action<OutboxOptions> configure)
        => messaging.UseOutbox(_ => _store, configure);

    protected override Task<OutboxUnitOfWork> BeginAsync(IServiceProvider services, bool transaction)
        => Task.FromResult<OutboxUnitOfWork>(new InMemoryUnitOfWork(services, _store, transaction));

    protected override Task ResetAsync(IServiceProvider services)
    {
        _store.Clear();
        return Task.CompletedTask;
    }
}

public class OutboxStagingTests(ITestOutputHelper output) : TestWithLoggingBase(output)
{
    /// <summary>The app's client decorators run when a message is staged, so headers they stamp from ambient state are kept.</summary>
    [Fact]
    public async Task Scope_RunsTheClientDecoratorsWhenStaging()
    {
        var store = new InMemoryOutboxStore();
        await using var transport = new InMemoryMessageTransport();
        await using var host = await MessagingTestHost.StartAsync(transport, Log, "outbox", m => m
            .DecorateClient(inner => new TenantStamping(inner))
            .UseOutbox(_ => store));

        await using (var work = new InMemoryUnitOfWork(host.Services, store, transaction: false))
        {
            TenantStamping.Tenant.Value = "acme";
            await work.Messages.SendAsync(new OutboxCommand { Value = 1 }, new SendOptions { Delay = TimeSpan.FromHours(1) }, TestCancellationToken);
            TenantStamping.Tenant.Value = null;
            await work.SaveAsync();
        }

        var staged = Assert.Single(store.Committed);
        Assert.Equal("acme", staged.Headers["tenant"]);
        Assert.NotNull(staged.DeliverAt);
        Assert.InRange(staged.DeliverAt.Value, DateTimeOffset.UtcNow.AddMinutes(59), DateTimeOffset.UtcNow.AddMinutes(61));
    }

    /// <summary>
    /// The app's outgoing middleware runs before a send or enqueue is staged, in the scope the clients were resolved
    /// from, so the headers it stamps are staged with the message and the job.
    /// </summary>
    [Fact]
    public async Task Scope_RunsTheOutgoingMiddlewareInTheCallersScopeBeforeStaging()
    {
        var store = new InMemoryOutboxStore();
        await using var transport = new InMemoryMessageTransport();
        await using var host = await MessagingTestHost.StartAsync(transport, Log, "outbox", m => m
            .UseOutgoingMiddleware((context, next, _) =>
            {
                context.Headers["tenant"] = context.Services.GetRequiredService<ScopedTenant>().Value ?? "none";
                return next();
            })
            .UseOutbox(_ => store), services => services.AddScoped<ScopedTenant>().AddFoundatioJobs(j => j.UseStore(new InMemoryJobStore())));

        await using (var request = host.Services.CreateAsyncScope())
        {
            request.ServiceProvider.GetRequiredService<ScopedTenant>().Value = "acme";
            var messages = request.ServiceProvider.GetRequiredService<IMessageClient>();
            var jobs = request.ServiceProvider.GetRequiredService<IJobClient>();
            await using var work = new InMemoryUnitOfWork(host.Services, store, transaction: false);
            using (work.BeginScope())
            {
                await messages.SendAsync(new OutboxCommand { Value = 1 }, new SendOptions { Delay = TimeSpan.FromHours(1) }, TestCancellationToken);
                await jobs.EnqueueAsync(new OutboxJob { Value = 2 }, new EnqueueOptions { Delay = TimeSpan.FromHours(1) }, TestCancellationToken);
            }

            await work.SaveAsync();
        }

        Assert.Equal(2, store.Committed.Count);
        Assert.All(store.Committed, staged => Assert.Equal("acme", staged.Headers["tenant"]));
    }

    private sealed class ScopedTenant
    {
        public string? Value { get; set; }
    }

    /// <summary>On a transport that deduplicates, a staged message's deduplication id defaults to its id, so a resend after a crash is dropped.</summary>
    [Fact]
    public async Task Scope_OnADeduplicatingTransport_DeduplicatesByMessageId()
    {
        var store = new InMemoryOutboxStore();
        await using var transport = new InMemoryMessageTransport(new TransportCapabilities { Deduplication = true });
        await using var host = await MessagingTestHost.StartAsync(transport, Log, "outbox", m => m.UseOutbox(_ => store));

        await using (var work = new InMemoryUnitOfWork(host.Services, store, transaction: false))
        {
            await work.Messages.SendAsync(new OutboxCommand { Value = 1 }, new SendOptions { MessageId = "m-1" }, TestCancellationToken);
            await work.Messages.SendAsync(new OutboxCommand { Value = 2 }, new SendOptions { MessageId = "m-2", DeduplicationId = "own" }, TestCancellationToken);
            await work.SaveAsync();
        }

        Assert.Equal("m-1", store.Committed.Single(m => m.Id == "m-1").DeduplicationId);
        Assert.Equal("own", store.Committed.Single(m => m.Id == "m-2").DeduplicationId);
    }

    /// <summary>The dispatcher reports its state with the message processors, so the messaging health check covers it.</summary>
    [Fact]
    public async Task UseOutbox_ReportsTheDispatcherInMessagingStatus()
    {
        var store = new InMemoryOutboxStore();
        await using var transport = new InMemoryMessageTransport();
        await using var host = await MessagingTestHost.StartAsync(transport, Log, "outbox", m => m.UseOutbox(_ => store));
        var status = host.Services.GetRequiredService<MessagingStatus>();

        await WaitForAsync(() => status.GetProcessors().Any(p => p is { Name: "outbox", State: ProcessingState.Running }));

        Assert.Equal(0, status.GetProcessors().Single(p => p.Name == "outbox").Active);
    }

    [Fact]
    public void UseOutbox_Twice_Throws()
    {
        var store = new InMemoryOutboxStore();
        var services = new ServiceCollection();

        Assert.Throws<InvalidOperationException>(() => services.AddFoundatioMessaging(m => m.UseInMemory().UseOutbox(_ => store).UseOutbox(_ => store)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(OutboxOptions.MaxBatchSize + 1)]
    public async Task UseOutbox_WithAnInvalidBatchSize_FailsToStart(int batchSize)
    {
        await using var transport = new InMemoryMessageTransport();

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => MessagingTestHost.StartAsync(transport, Log, "outbox", m => m.UseOutbox(_ => new InMemoryOutboxStore(), o => o.BatchSize = batchSize)));
    }

    /// <summary>The backlog metrics report the outbox's pending and parked counts and how long the oldest pending message has waited.</summary>
    [Fact]
    public async Task AddBacklogMetrics_WithAnOutbox_ReportsItsCounts()
    {
        var store = new InMemoryOutboxStore();
        store.Commit([Staged("a", DateTimeOffset.UtcNow.AddSeconds(-30)), Staged("b", DateTimeOffset.UtcNow)]);
        await store.ClaimAsync(10, TimeSpan.FromMinutes(1), TestCancellationToken);
        await store.ParkAsync("b", "Too large", TestCancellationToken);
        await using var transport = new InMemoryMessageTransport();
        await using var host = await MessagingTestHost.StartAsync(transport, Log, "outbox", m => m
            .UseOutbox(_ => store)
            .AddBacklogMetrics(b => b.Interval = TimeSpan.FromMilliseconds(50)));

        await WaitForAsync(() => ObserveOutboxGauges().Pending is not null);

        var (pending, parked, age) = ObserveOutboxGauges();
        Assert.Equal(1, pending);
        Assert.Equal(1, parked);
        Assert.InRange(age!.Value, 29, 120);
    }

    private static StagedMessage Staged(string id, DateTimeOffset createdAt) => new()
    {
        Id = id,
        Destination = "queue:outbox-gauge",
        MessageType = "OutboxCommand",
        Body = new byte[] { 1 },
        CreatedAt = createdAt
    };

    private static (long? Pending, long? Parked, double? Age) ObserveOutboxGauges()
    {
        long? pending = null, parked = null;
        double? age = null;
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, l) =>
            {
                if (instrument.Meter.Name == FoundatioDiagnostics.Meter.Name && instrument.Name.StartsWith("foundatio.messaging.outbox.", StringComparison.Ordinal))
                    l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
        {
            foreach (var tag in tags)
            {
                if (tag.Key == "foundatio.message.state" && tag.Value is "pending")
                    pending = value;
                else if (tag.Key == "foundatio.message.state" && tag.Value is "parked")
                    parked = value;
            }
        });
        listener.SetMeasurementEventCallback<double>((_, value, _, _) => age = value);
        listener.Start();
        listener.RecordObservableInstruments();
        return (pending, parked, age);
    }

    private async Task WaitForAsync(Func<bool> condition)
    {
        var deadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 10;
        while (true)
        {
            if (condition())
                return;

            Assert.True(Stopwatch.GetTimestamp() < deadline, "The condition was not met in time.");
            await Task.Delay(25, TestCancellationToken);
        }
    }

    private sealed class TenantStamping(IMessageClient inner) : MessageClientDecorator(inner)
    {
        public static readonly AsyncLocal<string?> Tenant = new();

        public override Task<string> SendAsync<T>(T message, SendOptions? options = null, CancellationToken cancellationToken = default)
        {
            var headers = new Dictionary<string, string>(options?.Headers ?? new Dictionary<string, string>()) { ["tenant"] = Tenant.Value ?? "none" };
            return base.SendAsync(message, (options ?? new SendOptions()) with { Headers = headers }, cancellationToken);
        }
    }
}

/// <summary>An outbox store kept in memory, whose units of work commit to it, for tests of core's outbox.</summary>
internal sealed class InMemoryOutboxStore : IOutboxStore
{
    private readonly object _lock = new();
    private readonly Dictionary<string, Row> _rows = new(StringComparer.Ordinal);
    private readonly List<StagedMessage> _committed = [];

    /// <summary>Every message committed so far, including those already sent.</summary>
    public IReadOnlyList<StagedMessage> Committed
    {
        get
        {
            lock (_lock)
                return _committed.ToList();
        }
    }

    public void Commit(IEnumerable<StagedMessage> messages)
    {
        lock (_lock)
        {
            foreach (var message in messages)
            {
                _rows.Add(message.Id, new Row(message));
                _committed.Add(message);
            }
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _rows.Clear();
            _committed.Clear();
        }
    }

    public Task<IReadOnlyList<StagedMessage>> ClaimAsync(int maxCount, TimeSpan lease, CancellationToken cancellationToken = default)
    {
        var now = DateTimeOffset.UtcNow;
        lock (_lock)
        {
            var claimed = _rows.Values.Where(r => !r.Parked && (r.AvailableAt is null || r.AvailableAt <= now)).OrderBy(r => r.Message.CreatedAt).Take(maxCount).ToList();
            foreach (var row in claimed)
            {
                row.AvailableAt = now + lease;
                row.Attempts++;
            }

            return Task.FromResult<IReadOnlyList<StagedMessage>>(claimed.Select(r => r.Message with { Attempts = r.Attempts }).ToList());
        }
    }

    public Task CompleteAsync(IReadOnlyCollection<string> ids, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            foreach (string id in ids)
                _rows.Remove(id);
        }

        return Task.CompletedTask;
    }

    public Task RetryAsync(string id, TimeSpan delay, string error, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            if (_rows.TryGetValue(id, out var row) && !row.Parked)
                row.AvailableAt = DateTimeOffset.UtcNow + delay;
        }

        return Task.CompletedTask;
    }

    public Task ParkAsync(string id, string error, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            if (_rows.TryGetValue(id, out var row))
                row.Parked = true;
        }

        return Task.CompletedTask;
    }

    public Task<OutboxStats> GetStatsAsync(CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            var pending = _rows.Values.Where(r => !r.Parked).ToList();
            return Task.FromResult(new OutboxStats
            {
                Pending = pending.Count,
                Parked = _rows.Count - pending.Count,
                OldestPendingAt = pending.Count > 0 ? pending.Min(r => r.Message.CreatedAt) : null
            });
        }
    }

    private sealed class Row(StagedMessage message)
    {
        public StagedMessage Message { get; } = message;
        public DateTimeOffset? AvailableAt { get; set; }
        public bool Parked { get; set; }
        public int Attempts { get; set; }
    }
}

/// <summary>Buffers staged messages until it saves, or until it commits when it has a transaction.</summary>
internal sealed class InMemoryUnitOfWork : OutboxUnitOfWork, IOutboxWriter
{
    private readonly IOutboxStaging _staging;
    private readonly InMemoryOutboxStore _store;
    private readonly bool _transaction;
    private readonly List<StagedMessage> _unsaved = [];
    private readonly List<StagedMessage> _uncommitted = [];

    public InMemoryUnitOfWork(IServiceProvider services, InMemoryOutboxStore store, bool transaction) : base(services)
    {
        _staging = services.GetRequiredService<IOutboxStaging>();
        _store = store;
        _transaction = transaction;
    }

    public override TransactionalScope BeginScope() => new Scope(this);

    public ValueTask WriteAsync(IReadOnlyList<StagedMessage> messages, CancellationToken cancellationToken = default)
    {
        lock (_unsaved)
            _unsaved.AddRange(messages);

        return default;
    }

    public override Task SaveAsync()
    {
        lock (_unsaved)
        {
            if (_transaction)
            {
                _uncommitted.AddRange(_unsaved);
            }
            else
            {
                _store.Commit(_unsaved);
                _staging.NotifyCommitted();
            }

            _unsaved.Clear();
        }

        return Task.CompletedTask;
    }

    public override Task CommitAsync()
    {
        _store.Commit(_uncommitted);
        _uncommitted.Clear();
        _staging.NotifyCommitted();
        return Task.CompletedTask;
    }

    public override Task RollbackAsync()
    {
        _uncommitted.Clear();
        return Task.CompletedTask;
    }

    public override ValueTask DisposeAsync() => default;

    private sealed class Scope(IOutboxWriter writer) : TransactionalScope
    {
        protected override IOutboxWriter Writer => writer;
    }
}
