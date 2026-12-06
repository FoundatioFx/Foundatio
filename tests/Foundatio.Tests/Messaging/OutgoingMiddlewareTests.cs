using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Foundatio.Jobs;
using Foundatio.Messaging;
using Foundatio.Messaging.Outbox;
using Foundatio.Testing;
using Foundatio.Xunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Foundatio.Tests.Messaging;

/// <summary>
/// The send side of middleware, <see cref="IOutgoingMiddleware"/>, with the guide's tenant example: a scoped tenant
/// stamped on every send, publish and enqueue, and restored by message and job middleware, in a request, a message
/// handler and a job. Scope validation is on, as in Development.
/// </summary>
public class OutgoingMiddlewareTests : TestWithLoggingBase
{
    private const string TenantHeader = "tenant-id";
    private readonly ITestOutputHelper _output;
    private IHost? _host;

    public OutgoingMiddlewareTests(ITestOutputHelper output) : base(output)
    {
        _output = output;
    }

    [Fact]
    public async Task UseOutgoingMiddleware_TenantExample_FlowsTheTenantThroughRequestsHandlersAndJobs()
    {
        var seen = new ConcurrentQueue<string>();
        var harness = await StartAsync(seen, m => m.UseOutgoingMiddleware<TenantHeaderMiddleware>());

        // Two requests at once: each scope's tenant must reach its own messages and jobs, never the other's.
        await Task.WhenAll(PlaceOrderInRequestAsync("acme", 1), PlaceOrderInRequestAsync("globex", 2));
        await harness.WaitForIdleAsync(TimeSpan.FromSeconds(10), TestCancellationToken);

        Assert.Equal([
            "consumer 1: acme", "consumer 2: globex",
            "job 1: acme", "job 2: globex",
            "job notification 1: acme", "job notification 2: globex",
            "request job 1: acme", "request job 2: globex",
            "singleton notification 1: acme", "singleton notification 2: globex",
            "subscriber 1: acme", "subscriber 2: globex"
        ], seen.Order(StringComparer.Ordinal));
        Assert.All(harness.JobRuns, run => Assert.Equal(JobState.Succeeded, run.State));
    }

    /// <summary>
    /// A send and an enqueue inside a <see cref="TransactionalScope"/> get the tenant stamped before the scope holds or
    /// stages them: held by the harness's in-memory transport and job store until the commit, or staged in an outbox.
    /// A rolled-back request's writes never happen.
    /// </summary>
    [Theory]
    [InlineData("held")]
    [InlineData("outbox")]
    public async Task UseOutgoingMiddleware_TenantExample_InATransactionalScope_StampsTheWritesItHoldsOrStages(string kind)
    {
        var seen = new ConcurrentQueue<string>();
        var outbox = new InMemoryOutboxStore();
        var harness = await StartAsync(seen, m =>
        {
            m.UseOutgoingMiddleware<TenantHeaderMiddleware>();
            if (kind == "outbox")
                m.UseOutbox(_ => outbox);
        });

        await Task.WhenAll(PlaceOrderInTransactionAsync(kind, outbox, "acme", 1, commit: true), PlaceOrderInTransactionAsync(kind, outbox, "globex", 2, commit: false));
        await harness.WaitForIdleAsync(TimeSpan.FromSeconds(10), TestCancellationToken);

        Assert.Equal([
            "consumer 1: acme", "job 1: acme", "job notification 1: acme", "request job 1: acme", "singleton notification 1: acme", "subscriber 1: acme"
        ], seen.Order(StringComparer.Ordinal));
        if (kind == "outbox")
            Assert.All(outbox.Committed, staged => Assert.Equal("acme", staged.Headers[TenantHeader]));
    }

    private async Task PlaceOrderInTransactionAsync(string kind, InMemoryOutboxStore outbox, string tenant, int orderId, bool commit)
    {
        await using var request = _host!.Services.CreateAsyncScope();
        request.ServiceProvider.GetRequiredService<TenantContext>().TenantId = tenant;
        var messages = request.ServiceProvider.GetRequiredService<IMessageClient>();
        var jobs = request.ServiceProvider.GetRequiredService<IJobClient>();
        if (kind == "outbox")
        {
            await using var work = new InMemoryUnitOfWork(_host.Services, outbox, transaction: true);
            using (work.BeginScope())
            {
                await messages.SendAsync(new PlaceOrder(orderId), cancellationToken: TestCancellationToken);
                await jobs.EnqueueAsync(new RecordTenant("request job", orderId), cancellationToken: TestCancellationToken);
            }

            await work.SaveAsync();
            await (commit ? work.CommitAsync() : work.RollbackAsync());
            return;
        }

        using var transaction = new CommittingScope();
        await messages.SendAsync(new PlaceOrder(orderId), cancellationToken: TestCancellationToken);
        await jobs.EnqueueAsync(new RecordTenant("request job", orderId), cancellationToken: TestCancellationToken);
        if (commit)
            await transaction.CommitAsync();
    }

    /// <summary>A transaction that reports when it commits, as <c>SqlServerTransactionScope.Begin</c>'s does; disposed uncommitted, it rolls back.</summary>
    private sealed class CommittingScope() : TransactionalScope(reportsOutcome: true)
    {
        public Task CommitAsync() => OnCommittedAsync();
    }

    [Fact]
    public async Task UseOutgoingMiddleware_FromTheRootProviderOutsideAnyHandler_RunsInAScopeOfItsOwn()
    {
        var seen = new ConcurrentQueue<string>();
        var scopes = new ConcurrentBag<IServiceProvider>();
        var harness = await StartAsync(seen, m => m.UseOutgoingMiddleware((context, next, _) =>
        {
            scopes.Add(context.Services);
            context.Headers[TenantHeader] = context.Services.GetRequiredService<TenantContext>().TenantId ?? "none";
            return next();
        }));
        var client = _host!.Services.GetRequiredService<IMessageClient>();
        var jobs = _host.Services.GetRequiredService<IJobClient>();

        await client.PublishAsync(new OrderPlaced(7), cancellationToken: TestCancellationToken);
        await jobs.EnqueueAsync(new RecordTenant("root", 7), cancellationToken: TestCancellationToken);
        await harness.WaitForIdleAsync(TimeSpan.FromSeconds(10), TestCancellationToken);

        Assert.Equal(["root 7: none", "subscriber 7: none"], seen.Order(StringComparer.Ordinal));
        Assert.Equal(2, scopes.Distinct().Count());
        Assert.DoesNotContain(_host.Services, scopes);
    }

    [Fact]
    public async Task UseOutgoingMiddleware_SeesTheCallAndCanChangeItsHeaders_AndRegisteringTwiceRunsOnce()
    {
        var seen = new ConcurrentQueue<string>();
        var calls = new ConcurrentQueue<string>();
        var harness = await StartAsync(seen, m => m
            .UseOutgoingMiddleware<TenantHeaderMiddleware>()
            .UseOutgoingMiddleware((context, next, _) =>
            {
                calls.Enqueue($"{context.Kind} {context.JobName ?? String.Join(",", context.Messages.Select(message => message.GetType().Name))} {context.Arguments?.GetType().Name}".TrimEnd());
                context.Headers[TenantHeader] = context.Headers.TryGetValue(TenantHeader, out string? tenant) ? tenant.ToUpperInvariant() : "unknown";
                return next();
            }), j => j.UseOutgoingMiddleware<TenantHeaderMiddleware>());
        var client = _host!.Services.GetRequiredService<IMessageClient>();
        var jobs = _host.Services.GetRequiredService<IJobClient>();

        await client.PublishBatchAsync([new OrderPlaced(1), new OrderPlaced(2)], cancellationToken: TestCancellationToken);
        await jobs.EnqueueAsync(new RecordTenant("root", 3), new EnqueueOptions { Headers = new Dictionary<string, string> { [TenantHeader] = "initech" } }, TestCancellationToken);
        await harness.WaitForIdleAsync(TimeSpan.FromSeconds(10), TestCancellationToken);

        Assert.Equal(["Publish OrderPlaced,OrderPlaced", "Enqueue outgoing.record-tenant RecordTenant"], calls);
        Assert.Equal(["root 3: INITECH", "subscriber 1: unknown", "subscriber 2: unknown"], seen.Order(StringComparer.Ordinal));
        Assert.Equal("INITECH", Assert.Single(harness.JobRuns).Headers[TenantHeader]);
    }

    /// <summary>
    /// A middleware groups every message by the caller's tenant (for SQS fair queues) without each call site passing
    /// it: a caller's own key, from the options or a batch's selector, wins where the middleware keeps it, and setting
    /// one on a job enqueue throws.
    /// </summary>
    [Fact]
    public async Task UseOutgoingMiddleware_SetsTheGroupKey_ForMessagesWithoutTheirOwn()
    {
        var seen = new ConcurrentQueue<string>();
        string? enqueueError = null;
        var harness = await StartAsync(seen, m => m.UseOutgoingMiddleware<TenantHeaderMiddleware>().UseOutgoingMiddleware((context, next, _) =>
        {
            if (context.Kind == OutgoingKind.Enqueue)
            {
                enqueueError = Assert.Throws<InvalidOperationException>(() => context.GroupKey = "tenant").Message;
                Assert.Null(context.GroupKey);
            }
            else
            {
                context.GroupKey ??= context.Headers.TryGetValue(TenantHeader, out string? tenant) ? tenant : null;
            }

            return next();
        }));

        await using (var request = _host!.Services.CreateAsyncScope())
        {
            request.ServiceProvider.GetRequiredService<TenantContext>().TenantId = "acme";
            var client = request.ServiceProvider.GetRequiredService<IMessageClient>();
            await client.PublishAsync(new OrderPlaced(1), cancellationToken: TestCancellationToken);
            await client.PublishAsync(new OrderPlaced(2), new PublishOptions { GroupKey = "order-2" }, TestCancellationToken);
            await client.PublishBatchAsync([new OrderPlaced(3), new OrderPlaced(4)], o => new MessageKeys { GroupKey = o.OrderId == 3 ? "order-3" : null }, cancellationToken: TestCancellationToken);
            await request.ServiceProvider.GetRequiredService<IJobClient>().EnqueueAsync(new RecordTenant("request job", 5), cancellationToken: TestCancellationToken);
        }

        await harness.WaitForIdleAsync(TimeSpan.FromSeconds(10), TestCancellationToken);

        Assert.Equal(["1 acme", "2 order-2", "3 order-3", "4 acme"],
            harness.PublishedMessages.Select(m => $"{((OrderPlaced)m.Message!).OrderId} {m.GroupKey}").Order(StringComparer.Ordinal));
        Assert.Equal(["1 acme", "2 order-2", "3 order-3", "4 acme"],
            harness.HandledMessages.Where(m => m.Message is OrderPlaced).Select(m => $"{((OrderPlaced)m.Message!).OrderId} {m.GroupKey}").Order(StringComparer.Ordinal));
        Assert.Contains("jobs have no group key", enqueueError);
    }

    [Fact]
    public async Task UseOutgoingMiddleware_ThatThrowsOrSkipsNext_FailsTheCallAndSendsNothing()
    {
        var seen = new ConcurrentQueue<string>();
        var harness = await StartAsync(seen, m => m.UseOutgoingMiddleware((context, next, _) => context.Messages.FirstOrDefault() switch
        {
            OrderPlaced { OrderId: 1 } => throw new InvalidOperationException("Rejected by middleware"),
            OrderPlaced { OrderId: 2 } => Task.CompletedTask,
            _ => next()
        }));
        var client = _host!.Services.GetRequiredService<IMessageClient>();

        var rejected = await Assert.ThrowsAsync<InvalidOperationException>(() => client.PublishAsync(new OrderPlaced(1), cancellationToken: TestCancellationToken));
        var skipped = await Assert.ThrowsAsync<InvalidOperationException>(() => client.PublishAsync(new OrderPlaced(2), cancellationToken: TestCancellationToken));
        await client.PublishAsync(new OrderPlaced(3), cancellationToken: TestCancellationToken);
        await harness.WaitForIdleAsync(TimeSpan.FromSeconds(10), TestCancellationToken);

        Assert.Equal("Rejected by middleware", rejected.Message);
        Assert.Contains("without calling next", skipped.Message);
        Assert.Equal(["subscriber 3: "], seen);
        Assert.Equal([3], harness.Published<OrderPlaced>().Select(o => o.OrderId));
    }

    [Fact]
    public async Task UseOutgoingMiddleware_None_GivesOutTheSingletonClients()
    {
        var seen = new ConcurrentQueue<string>();
        await StartAsync(seen, _ => { });
        await using var scope = _host!.Services.CreateAsyncScope();

        Assert.Same(_host.Services.GetRequiredService<IMessageClient>(), scope.ServiceProvider.GetRequiredService<IMessageClient>());
        Assert.Same(_host.Services.GetRequiredService<IJobClient>(), scope.ServiceProvider.GetRequiredService<IJobClient>());
    }

    private async Task PlaceOrderInRequestAsync(string tenant, int orderId)
    {
        await using var request = _host!.Services.CreateAsyncScope();
        request.ServiceProvider.GetRequiredService<TenantContext>().TenantId = tenant;
        await request.ServiceProvider.GetRequiredService<IMessageClient>().SendAsync(new PlaceOrder(orderId), cancellationToken: TestCancellationToken);
        await request.ServiceProvider.GetRequiredService<IJobClient>().EnqueueAsync(new RecordTenant("request job", orderId), cancellationToken: TestCancellationToken);
    }

    public override async ValueTask DisposeAsync()
    {
        if (_host is not null)
        {
            await _host.StopAsync(CancellationToken.None);
            _host.Dispose();
        }

        await base.DisposeAsync();
    }

    private async Task<FoundatioTestHarness> StartAsync(ConcurrentQueue<string> seen, Action<FoundatioMessagingBuilder> configure, Action<FoundatioJobsBuilder>? configureJobs = null)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = Environments.Development });
        builder.Logging.ClearProviders().AddTestLogger(_output);
        builder.Services.AddSingleton(seen);
        builder.Services.AddScoped<TenantContext>();
        builder.Services.AddSingleton<Notifier>();
        builder.Services.AddFoundatioMessaging(m => configure(m
            .UseInMemory()
            .UseMiddleware<TenantMiddleware>()
            .AddConsumer<PlaceOrderHandler>()
            .AddConsumer<NotifyCustomerHandler>()
            .AddSubscriber<OrderPlacedHandler>()));
        builder.Services.AddFoundatioJobs(j =>
        {
            j.UseInMemory().UseMiddleware<TenantMiddleware>().AddJob<ShipOrderJob>().AddJob<RecordTenantJob>();
            configureJobs?.Invoke(j);
        });
        builder.Services.AddFoundatioTestHarness(o => o.RetryDelay = TimeSpan.Zero);
        _host = builder.Build();
        await _host.StartAsync(TestCancellationToken);
        return _host.Services.GetRequiredService<FoundatioTestHarness>();
    }

    public sealed class TenantContext
    {
        public string? TenantId { get; set; }
    }

    /// <summary>Restores the tenant from the header of every message and job.</summary>
    public sealed class TenantMiddleware(TenantContext tenant) : IMessageMiddleware, IJobMiddleware
    {
        public Task InvokeAsync(object message, IMessageContext context, Func<Task> next, CancellationToken cancellationToken)
        {
            tenant.TenantId = context.Headers.GetValueOrDefault(TenantHeader);
            return next();
        }

        public Task InvokeAsync(object? arguments, IJobContext context, Func<Task> next, CancellationToken cancellationToken)
        {
            tenant.TenantId = context.Headers.GetValueOrDefault(TenantHeader);
            return next();
        }
    }

    /// <summary>Stamps the caller's tenant on every send, publish and enqueue.</summary>
    public sealed class TenantHeaderMiddleware(TenantContext tenant) : IOutgoingMiddleware
    {
        public Task InvokeAsync(OutgoingContext context, Func<Task> next, CancellationToken cancellationToken)
        {
            if (tenant.TenantId is { } tenantId)
                context.Headers.TryAdd(TenantHeader, tenantId);

            return next();
        }
    }

    public record PlaceOrder(int OrderId);

    public record OrderPlaced(int OrderId);

    public record NotifyCustomer(string From, int OrderId);

    [Job(Name = "outgoing.ship-order")]
    public record ShipOrder(int OrderId);

    [Job(Name = "outgoing.record-tenant")]
    public record RecordTenant(string Step, int OrderId);

    /// <summary>A singleton that sends with the client it was given at construction, from the root provider.</summary>
    public sealed class Notifier(IMessageClient messages)
    {
        public Task NotifyAsync(int orderId, CancellationToken cancellationToken) => messages.SendAsync(new NotifyCustomer("singleton", orderId), cancellationToken: cancellationToken);
    }

    /// <summary>Handles the request's command: publishes an event and enqueues a job with its own scoped clients.</summary>
    public sealed class PlaceOrderHandler(TenantContext tenant, IMessageClient messages, IJobClient jobs, ConcurrentQueue<string> seen) : IMessageHandler<PlaceOrder>
    {
        public async Task HandleAsync(PlaceOrder message, IMessageContext context, CancellationToken cancellationToken)
        {
            seen.Enqueue($"consumer {message.OrderId}: {tenant.TenantId}");
            await messages.PublishAsync(new OrderPlaced(message.OrderId), cancellationToken: cancellationToken);
            await jobs.EnqueueAsync(new ShipOrder(message.OrderId), cancellationToken: cancellationToken);
        }
    }

    public sealed class OrderPlacedHandler(TenantContext tenant, ConcurrentQueue<string> seen) : IMessageHandler<OrderPlaced>
    {
        public Task HandleAsync(OrderPlaced message, IMessageContext context, CancellationToken cancellationToken)
        {
            seen.Enqueue($"subscriber {message.OrderId}: {tenant.TenantId}");
            return Task.CompletedTask;
        }
    }

    /// <summary>A job that sends from its scope, and through a singleton holding a root client.</summary>
    public sealed class ShipOrderJob(TenantContext tenant, IMessageClient messages, Notifier notifier, ConcurrentQueue<string> seen) : IJobHandler<ShipOrder>
    {
        public async Task HandleAsync(ShipOrder arguments, IJobContext context, CancellationToken cancellationToken)
        {
            seen.Enqueue($"job {arguments.OrderId}: {tenant.TenantId}");
            await messages.SendAsync(new NotifyCustomer("job", arguments.OrderId), cancellationToken: cancellationToken);
            await notifier.NotifyAsync(arguments.OrderId, cancellationToken);
        }
    }

    public sealed class NotifyCustomerHandler(TenantContext tenant, ConcurrentQueue<string> seen) : IMessageHandler<NotifyCustomer>
    {
        public Task HandleAsync(NotifyCustomer message, IMessageContext context, CancellationToken cancellationToken)
        {
            seen.Enqueue($"{message.From} notification {message.OrderId}: {tenant.TenantId}");
            return Task.CompletedTask;
        }
    }

    public sealed class RecordTenantJob(TenantContext tenant, ConcurrentQueue<string> seen) : IJobHandler<RecordTenant>
    {
        public Task HandleAsync(RecordTenant arguments, IJobContext context, CancellationToken cancellationToken)
        {
            seen.Enqueue($"{arguments.Step} {arguments.OrderId}: {tenant.TenantId}");
            return Task.CompletedTask;
        }
    }
}
