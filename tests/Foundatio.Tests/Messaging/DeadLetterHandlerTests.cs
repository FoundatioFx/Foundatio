using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Foundatio.Messaging;
using Foundatio.Resilience;
using Foundatio.Testing;
using Foundatio.Xunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Foundatio.Tests.Messaging;

/// <summary><see cref="IDeadLetterHandler{T}"/>: a handler class acting once when a message it handles is dead-lettered.</summary>
public class DeadLetterHandlerTests : TestWithLoggingBase
{
    private IHost? _host;

    public DeadLetterHandlerTests(ITestOutputHelper output) : base(output)
    {
    }

    [Fact]
    public async Task OnDeadLetteredAsync_WhenAttemptsRunOut_RunsOnceOnTheLastAttempt()
    {
        var log = new SubmissionLog();
        var harness = await StartAsync(m => m.AddConsumer<SubmitBatchHandler>(new HandlerOptions { RetryPolicy = new RetryPolicy { MaxAttempts = 3 } }), log);
        var client = _host!.Services.GetRequiredService<IMessageClient>();

        await client.SendAsync(new SubmitBatch(7, Fail: true), cancellationToken: TestCancellationToken);
        await harness.WaitForIdleAsync(TimeSpan.FromSeconds(10), TestCancellationToken);

        Assert.Equal([MessageOutcome.Retried, MessageOutcome.Retried, MessageOutcome.DeadLettered], harness.HandledMessages.Select(m => m.Outcome));
        var faulted = Assert.Single(log.Faulted);
        Assert.Equal((7, 3, "InvalidOperationException: Bank rejected batch 7", typeof(InvalidOperationException)), faulted);
    }

    [Fact]
    public async Task OnDeadLetteredAsync_WhenTheHandlerDeadLettersOrThrowsANonRetriedException_Runs()
    {
        var log = new SubmissionLog();
        var harness = await StartAsync(m => m.AddConsumer<SubmitBatchHandler>(new HandlerOptions { RetryPolicy = RetryPolicy.Default.DoNotRetry<ArgumentException>() }), log);
        var client = _host!.Services.GetRequiredService<IMessageClient>();

        await client.SendBatchAsync([new SubmitBatch(1, Invalid: true), new SubmitBatch(2, Reject: true), new SubmitBatch(3)], cancellationToken: TestCancellationToken);
        await harness.WaitForIdleAsync(TimeSpan.FromSeconds(10), TestCancellationToken);

        Assert.Equal([
            (1, 1, "ArgumentException: Batch 1 is empty", typeof(ArgumentException)),
            (2, 1, "Rejected by the handler", null)
        ], log.Faulted.OrderBy(f => f.BatchId));
        Assert.Equal([3], log.Submitted);
        Assert.Equal(2, harness.HandledMessages.Count(m => m.Outcome == MessageOutcome.DeadLettered));
    }

    [Fact]
    public async Task OnDeadLetteredAsync_ThatThrows_StillDeadLettersTheMessage()
    {
        var log = new SubmissionLog { FailToMarkFaulted = true };
        var harness = await StartAsync(m => m.AddConsumer<SubmitBatchHandler>(new HandlerOptions { RetryPolicy = RetryPolicy.None }), log);
        var client = _host!.Services.GetRequiredService<IMessageClient>();

        await client.SendAsync(new SubmitBatch(4, Fail: true), cancellationToken: TestCancellationToken);
        await harness.WaitForIdleAsync(TimeSpan.FromSeconds(10), TestCancellationToken);

        Assert.Equal(MessageOutcome.DeadLettered, Assert.Single(harness.HandledMessages).Outcome);
        Assert.Single(log.Faulted);
        Assert.Contains(Log.LogEntries, e => e.LogLevel == LogLevel.Error && e.Message.Contains("SubmitBatchHandler", StringComparison.Ordinal) && e.Message.Contains("dead-letter", StringComparison.Ordinal));
    }

    [Fact]
    public async Task OnDeadLetteredAsync_CancelledByShutdown_IsNotLoggedAsAnError()
    {
        var log = new SubmissionLog { WaitForCancellation = true };
        await StartAsync(m => m.AddConsumer<SubmitBatchHandler>(new HandlerOptions { RetryPolicy = RetryPolicy.None }), log,
            s => s.Configure<MessagingOptions>(o => o.ShutdownTimeout = TimeSpan.FromMilliseconds(100)));
        var client = _host!.Services.GetRequiredService<IMessageClient>();

        await client.SendAsync(new SubmitBatch(5, Fail: true), cancellationToken: TestCancellationToken);
        await log.Waiting.Task.WaitAsync(TimeSpan.FromSeconds(10), TestCancellationToken);
        await _host.StopAsync(TestCancellationToken);

        Assert.Single(log.Faulted);
        Assert.DoesNotContain(Log.LogEntries, e => e.Message.Contains("threw while handling the dead-lettering", StringComparison.Ordinal));
    }

    [Fact]
    public async Task OnDeadLetteredAsync_OnASharedSubscription_RunsForTheHandlersThatImplementIt()
    {
        var log = new SubmissionLog();
        var harness = await StartAsync(m => m
            .AddSubscriber<BatchSettledAuditor>(new SubscriptionOptions { RetryPolicy = RetryPolicy.None })
            .AddSubscriber<BatchSettled>((_, _, _) => throw new InvalidOperationException("Ledger is down"), new SubscriptionOptions { RetryPolicy = RetryPolicy.None }), log);
        var client = _host!.Services.GetRequiredService<IMessageClient>();

        await client.PublishAsync(new BatchSettled(9), cancellationToken: TestCancellationToken);
        await harness.WaitForIdleAsync(TimeSpan.FromSeconds(10), TestCancellationToken);

        Assert.Equal(MessageOutcome.DeadLettered, Assert.Single(harness.HandledMessages).Outcome);
        Assert.Equal([(9, 1, "InvalidOperationException: Ledger is down", typeof(InvalidOperationException))], log.Faulted);
    }

    [Fact]
    public async Task OnDeadLetteredAsync_RunsInsideTheMiddleware_WhichSeesIsDeadLettering()
    {
        var log = new SubmissionLog();
        var harness = await StartAsync(m => m
            .UseMiddleware<TenantMiddleware>()
            .AddConsumer<TenantBatchHandler>(new HandlerOptions { RetryPolicy = RetryPolicy.None }), log);
        var client = _host!.Services.GetRequiredService<IMessageClient>();

        await client.SendAsync(new SubmitBatch(5, Fail: true), new SendOptions { Headers = new Dictionary<string, string> { ["tenant-id"] = "acme" } }, TestCancellationToken);
        await harness.WaitForIdleAsync(TimeSpan.FromSeconds(10), TestCancellationToken);

        Assert.Equal(MessageOutcome.DeadLettered, Assert.Single(harness.HandledMessages).Outcome);
        Assert.Equal([
            "middleware: dead-lettering False",
            "handle: acme",
            "middleware: dead-lettering True",
            "dead-lettered: acme"
        ], log.Calls);
    }

    [Fact]
    public async Task OnDeadLetteredAsync_WhenTheMiddlewareSkipsOrThrowsWhileDeadLettering_StillDeadLettersTheMessage()
    {
        var log = new SubmissionLog();
        var harness = await StartAsync(m => m
            .UseMiddleware((message, context, next, _) =>
            {
                if (!context.IsDeadLettering)
                    return next();

                if (message is SubmitBatch { BatchId: 2 })
                    throw new InvalidOperationException("Tracking store is down");

                context.Retry();
                context.DeadLetter("Changed by the middleware");
                return Task.CompletedTask;
            })
            .AddConsumer<SubmitBatchHandler>(new HandlerOptions { RetryPolicy = RetryPolicy.None }), log);
        var client = _host!.Services.GetRequiredService<IMessageClient>();

        await client.SendBatchAsync([new SubmitBatch(1, Fail: true), new SubmitBatch(2, Fail: true)], cancellationToken: TestCancellationToken);
        await harness.WaitForIdleAsync(TimeSpan.FromSeconds(10), TestCancellationToken);

        Assert.Empty(log.Faulted);
        var handled = harness.HandledMessages.OrderBy(m => ((SubmitBatch)m.Message!).BatchId).ToList();
        Assert.All(handled, m => Assert.Equal(MessageOutcome.DeadLettered, m.Outcome));
        Assert.Equal(["InvalidOperationException: Bank rejected batch 1", "InvalidOperationException: Bank rejected batch 2"], handled.Select(m => m.Error));
        Assert.Contains(Log.LogEntries, e => e.LogLevel == LogLevel.Error && e.Message.Contains("SubmitBatchHandler", StringComparison.Ordinal) && e.Message.Contains("dead-letter", StringComparison.Ordinal));
    }

    [Fact]
    public void AddConsumer_WithADeadLetterHandlerForATypeItDoesNotHandle_Throws()
    {
        var services = new ServiceCollection();
        services.AddFoundatioMessaging(m =>
        {
            var ex = Assert.Throws<ArgumentException>(() => m.AddConsumer<MismatchedHandler>());
            Assert.Contains("IDeadLetterHandler<BatchSettled>", ex.Message);
        });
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

    private async Task<FoundatioTestHarness> StartAsync(Action<FoundatioMessagingBuilder> configure, SubmissionLog log, Action<IServiceCollection>? services = null)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddSingleton<ILoggerFactory>(Log);
        builder.Services.AddSingleton(log);
        builder.Services.AddScoped<TenantContext>();
        services?.Invoke(builder.Services);
        builder.Services.AddFoundatioMessaging(m => configure(m.UseServiceName("batches")));
        builder.Services.AddFoundatioTestHarness(o => o.RetryDelay = TimeSpan.Zero);
        _host = builder.Build();
        await _host.StartAsync(TestCancellationToken);
        return _host.Services.GetRequiredService<FoundatioTestHarness>();
    }

    [Message("dead-letter-handler.submit-batch")]
    public record SubmitBatch(int BatchId, bool Fail = false, bool Invalid = false, bool Reject = false);

    [Message("dead-letter-handler.batch-settled", Topic = "dead-letter-handler.batches")]
    public record BatchSettled(int BatchId);

    public sealed class SubmissionLog
    {
        public bool FailToMarkFaulted { get; init; }
        public bool WaitForCancellation { get; init; }
        public TaskCompletionSource Waiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ConcurrentQueue<int> Submitted { get; } = new();
        public ConcurrentQueue<string> Calls { get; } = new();
        public ConcurrentQueue<(int BatchId, int Attempt, string Reason, Type? Exception)> Faulted { get; } = new();

        public async Task MarkFaultedAsync(int batchId, IMessageContext context, string reason, Exception? exception, CancellationToken cancellationToken)
        {
            Faulted.Enqueue((batchId, context.Attempt, reason, exception?.GetType()));
            if (FailToMarkFaulted)
                throw new InvalidOperationException("The database is down");

            if (WaitForCancellation)
            {
                Waiting.TrySetResult();
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
        }
    }

    public sealed class SubmitBatchHandler(SubmissionLog log) : IMessageHandler<SubmitBatch>, IDeadLetterHandler<SubmitBatch>
    {
        public Task HandleAsync(SubmitBatch message, IMessageContext context, CancellationToken cancellationToken)
        {
            if (message.Fail)
                throw new InvalidOperationException($"Bank rejected batch {message.BatchId}");
            if (message.Invalid)
                throw new ArgumentException($"Batch {message.BatchId} is empty");
            if (message.Reject)
            {
                context.DeadLetter("Rejected by the handler");
                return Task.CompletedTask;
            }

            log.Submitted.Enqueue(message.BatchId);
            return Task.CompletedTask;
        }

        public Task OnDeadLetteredAsync(SubmitBatch message, IMessageContext context, string reason, Exception? exception, CancellationToken cancellationToken)
            => log.MarkFaultedAsync(message.BatchId, context, reason, exception, cancellationToken);
    }

    public sealed class TenantContext
    {
        public string? TenantId { get; set; }
    }

    public sealed class TenantMiddleware(TenantContext tenant, SubmissionLog log) : IMessageMiddleware
    {
        public Task InvokeAsync(object message, IMessageContext context, Func<Task> next, CancellationToken cancellationToken)
        {
            tenant.TenantId = context.Headers.GetValueOrDefault("tenant-id");
            log.Calls.Enqueue($"middleware: dead-lettering {context.IsDeadLettering}");
            return next();
        }
    }

    public sealed class TenantBatchHandler(TenantContext tenant, SubmissionLog log) : IMessageHandler<SubmitBatch>, IDeadLetterHandler<SubmitBatch>
    {
        public Task HandleAsync(SubmitBatch message, IMessageContext context, CancellationToken cancellationToken)
        {
            log.Calls.Enqueue($"handle: {tenant.TenantId}");
            throw new InvalidOperationException($"Bank rejected batch {message.BatchId}");
        }

        public Task OnDeadLetteredAsync(SubmitBatch message, IMessageContext context, string reason, Exception? exception, CancellationToken cancellationToken)
        {
            log.Calls.Enqueue($"dead-lettered: {tenant.TenantId}");
            return Task.CompletedTask;
        }
    }

    public sealed class BatchSettledAuditor(SubmissionLog log) : IMessageHandler<BatchSettled>, IDeadLetterHandler<BatchSettled>
    {
        public Task HandleAsync(BatchSettled message, IMessageContext context, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task OnDeadLetteredAsync(BatchSettled message, IMessageContext context, string reason, Exception? exception, CancellationToken cancellationToken)
            => log.MarkFaultedAsync(message.BatchId, context, reason, exception, cancellationToken);
    }

    public sealed class MismatchedHandler : IMessageHandler<SubmitBatch>, IDeadLetterHandler<BatchSettled>
    {
        public Task HandleAsync(SubmitBatch message, IMessageContext context, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task OnDeadLetteredAsync(BatchSettled message, IMessageContext context, string reason, Exception? exception, CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
