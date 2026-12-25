using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Exceptionless;
using Foundatio.Caching;
using Foundatio.Jobs;
using Foundatio.Lock;
using Foundatio.Queues;
using Foundatio.Tests.Utility;
using Foundatio.Xunit;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Foundatio.Tests.Jobs;

public abstract class JobQueueTestsBase : TestWithLoggingBase
{
    private readonly ActivitySource _activitySource = new(nameof(JobQueueTestsBase));

    public JobQueueTestsBase(ITestOutputHelper output) : base(output)
    {
    }

    protected abstract IQueue<SampleQueueWorkItem> GetSampleWorkItemQueue(int retries, TimeSpan retryDelay);

    /// <summary>
    /// The <c>messaging.system.name</c> tag value the provider under test is expected to report.
    /// </summary>
    protected virtual string ExpectedMessagingSystem => "foundatio";

    public virtual async Task ActivityWillFlowThroughQueueJobAsync()
    {
        using var queue = GetSampleWorkItemQueue(retries: 0, retryDelay: TimeSpan.Zero);
        await queue.DeleteQueueAsync();

        Activity? parentActivity = null;
        Activity? enqueueActivity = null;
        using var listener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == nameof(JobQueueTestsBase) || s.Name == "Foundatio",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStarted = a =>
            {
                if (a.OperationName == "Enqueue" && a.ParentSpanId == parentActivity?.SpanId)
                    enqueueActivity = a;

                if (a.OperationName != "ProcessQueueEntry")
                    return;

                Assert.NotNull(parentActivity);
                Assert.NotNull(enqueueActivity);
                Assert.Equal(parentActivity.RootId, a.RootId);
                Assert.Equal(ActivityKind.Consumer, a.Kind);
                Assert.Equal(enqueueActivity.SpanId, a.ParentSpanId);
            },
            ActivityStopped = a => { }
        };
        ActivitySource.AddActivityListener(listener);

        parentActivity = _activitySource.StartActivity("Parent");
        Assert.NotNull(parentActivity);

        string? enqueueTask = await queue.EnqueueAsync(new SampleQueueWorkItem
        {
            Created = DateTime.UtcNow,
            Path = "somepath"
        });

        // clear activity and then verify that Activity.Current = null;
        var job = new SampleQueueJob(queue, loggerFactory: Log);
        await job.RunAsync();

        var stats = await queue.GetQueueStatsAsync();
        Assert.Equal(0, stats.Queued);
        Assert.Equal(1, stats.Enqueued);
        Assert.Equal(1, stats.Dequeued);
    }

    public virtual async Task CanRunQueueJobAsync()
    {
        const int workItemCount = 100;
        using var queue = GetSampleWorkItemQueue(retries: 0, retryDelay: TimeSpan.Zero);
        await queue.DeleteQueueAsync();

        var enqueueTask = Parallel.ForEachAsync(Enumerable.Range(1, workItemCount), async (index, _) => await queue.EnqueueAsync(new SampleQueueWorkItem
        {
            Created = DateTime.UtcNow,
            Path = "somepath" + index
        }));

        var job = new SampleQueueJob(queue, loggerFactory: Log);
        await Task.Delay(10);
        await Task.WhenAll(job.RunUntilEmptyAsync(), enqueueTask);

        var stats = await queue.GetQueueStatsAsync();
        Assert.Equal(0, stats.Queued);
        Assert.Equal(workItemCount, stats.Enqueued);
        Assert.Equal(workItemCount, stats.Dequeued);
    }

    public virtual async Task CanRunQueueJobWithLockFailAsync()
    {
        const int workItemCount = 10;
        const int allowedLockCount = 5;
        Log.SetLogLevel<ThrottlingLockProvider>(LogLevel.Trace);

        using var queue = GetSampleWorkItemQueue(retries: 3, retryDelay: TimeSpan.Zero);
        Assert.NotNull(queue);

        await queue.DeleteQueueAsync();

        var enqueueTask = Parallel.ForEachAsync(Enumerable.Range(1, workItemCount), async (index, _) =>
        {
            _logger.LogInformation("Enqueue #{Index}", index);
            await queue.EnqueueAsync(new SampleQueueWorkItem
            {
                Created = DateTime.UtcNow,
                Path = "somepath" + index
            });
        });

        var lockProvider = new ThrottlingLockProvider(new InMemoryCacheClient(o => o.LoggerFactory(Log)), allowedLockCount, TimeSpan.FromDays(1), null, null, Log);
        var job = new SampleQueueJobWithLocking(queue, lockProvider, loggerFactory: Log);
        await Task.Delay(10);
        _logger.LogInformation("Starting RunUntilEmptyAsync");
        await Task.WhenAll(job.RunUntilEmptyAsync(), enqueueTask);
        _logger.LogInformation("Done RunUntilEmptyAsync");

        var stats = await queue.GetQueueStatsAsync();
        Assert.Equal(0, stats.Queued);
        Assert.Equal(workItemCount, stats.Enqueued);
        Assert.Equal(allowedLockCount, stats.Completed);
        Assert.Equal(allowedLockCount * 4, stats.Abandoned);
        Assert.Equal(allowedLockCount, stats.Deadletter);
    }

    public virtual async Task CanRunMultipleQueueJobsAsync()
    {
        const int jobCount = 5;
        const int workItemCount = 100;

        Log.SetLogLevel<SampleQueueWithRandomErrorsAndAbandonsJob>(LogLevel.Information);

        var queues = new List<IQueue<SampleQueueWorkItem>>();
        try
        {
            for (int i = 0; i < jobCount; i++)
            {
                var q = GetSampleWorkItemQueue(retries: 1, retryDelay: TimeSpan.Zero);
                await q.DeleteQueueAsync();
                queues.Add(q);
            }
            _logger.LogInformation("Done setting up queues");

            var enqueueTask = Parallel.ForEachAsync(Enumerable.Range(1, workItemCount), async (_, _) =>
            {
                var queue = queues[RandomData.GetInt(0, jobCount - 1)];
                await queue.EnqueueAsync(new SampleQueueWorkItem
                {
                    Created = DateTime.UtcNow,
                    Path = RandomData.GetString()
                });
            });
            _logger.LogInformation("Done enqueueing");

            using var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(TestCancellationToken);
            await Parallel.ForEachAsync(Enumerable.Range(1, jobCount), TestCancellationToken, async (index, _) =>
            {
                var queue = queues[index - 1];
                var job = new SampleQueueWithRandomErrorsAndAbandonsJob(queue, loggerFactory: Log);
                await job.RunUntilEmptyAsync(cancellationTokenSource.Token);
                await cancellationTokenSource.CancelAsync();
            });
            _logger.LogInformation("Done running jobs until empty");

            await enqueueTask;

            var queueStats = new List<QueueStats>();
            for (int i = 0; i < queues.Count; i++)
            {
                var stats = await queues[i].GetQueueStatsAsync();
                _logger.LogInformation("Queue#{Id}: Working: {Working} Completed: {Completed} Abandoned: {Abandoned} Error: {Errors} Deadletter: {Deadletter}", i, stats.Working, stats.Completed, stats.Abandoned, stats.Errors, stats.Deadletter);
                queueStats.Add(stats);
            }
            _logger.LogInformation("Done getting queue stats");

            Assert.InRange(queueStats.Sum(s => s.Completed), 0, workItemCount);
        }
        finally
        {
            foreach (var q in queues)
            {
                await q.DeleteQueueAsync();
                q.Dispose();
            }
        }
    }

    public virtual async Task GetQueueEntryLockAsync_WhenLockThrows_AbandonsQueueEntry()
    {
        // Arrange
        using var queue = GetSampleWorkItemQueue(retries: 0, retryDelay: TimeSpan.Zero);
        await queue.DeleteQueueAsync();

        await queue.EnqueueAsync(new SampleQueueWorkItem
        {
            Created = DateTime.UtcNow,
            Path = "somepath"
        });

        var job = new SampleQueueJobWithThrowingLock(queue, loggerFactory: Log);

        // Act
        var result = await job.RunAsync();

        // Assert
        Assert.False(result.IsSuccess);
        Assert.NotNull(result.Error);
        Assert.IsType<InvalidOperationException>(result.Error);

        var stats = await queue.GetQueueStatsAsync();
        Assert.Equal(0, stats.Queued);
        Assert.Equal(1, stats.Enqueued);
        Assert.Equal(1, stats.Abandoned);
        Assert.Equal(0, stats.Completed);
    }

    public virtual async Task RunAsync_WithInvalidTraceParent_StartsNewRootAsync()
    {
        // Arrange
        using var queue = GetSampleWorkItemQueue(retries: 0, retryDelay: TimeSpan.Zero);
        await queue.DeleteQueueAsync();
        using var collector = new ActivityCollector();

        string? entryId = await queue.EnqueueAsync(new SampleQueueWorkItem { Created = DateTime.UtcNow, Path = "somepath" }, new QueueEntryOptions
        {
            CorrelationId = "order-42",
            Properties = new Dictionary<string, string> { { "traceparent", "not-a-trace-parent" } }
        });
        Assert.NotNull(entryId);

        // Act
        var job = new SampleQueueJob(queue, loggerFactory: Log);
        var result = await job.RunAsync();

        // Assert
        Assert.True(result.IsSuccess);
        var activity = await collector.WaitForStoppedAsync(a => a.OperationName == "ProcessQueueEntry" && Equals(a.GetTagItem("Id"), entryId));
        Assert.False(activity.HasRemoteParent);
    }

    public virtual async Task RunAsync_WithLegacyCorrelationIdOnly_ContinuesTraceAsync()
    {
        // Arrange
        using var queue = GetSampleWorkItemQueue(retries: 0, retryDelay: TimeSpan.Zero);
        await queue.DeleteQueueAsync();
        using var collector = new ActivityCollector();
        var traceId = ActivityTraceId.CreateRandom();
        var spanId = ActivitySpanId.CreateRandom();

        await queue.EnqueueAsync(new SampleQueueWorkItem { Created = DateTime.UtcNow, Path = "somepath" }, new QueueEntryOptions
        {
            CorrelationId = $"00-{traceId.ToHexString()}-{spanId.ToHexString()}-01"
        });

        // Act
        var job = new SampleQueueJob(queue, loggerFactory: Log);
        await job.RunAsync();

        // Assert
        var activity = await collector.WaitForStoppedAsync(a => a.OperationName == "ProcessQueueEntry" && a.TraceId == traceId);
        Assert.True(activity.HasRemoteParent);

        // The enqueue span joins the caller's trace, and its context is what the job continues.
        var enqueue = await collector.WaitForStoppedAsync(a => a.OperationName == "Enqueue" && a.TraceId == traceId);
        Assert.Equal(spanId, enqueue.ParentSpanId);
        Assert.Equal(enqueue.SpanId, activity.ParentSpanId);
    }

    public virtual async Task RunAsync_WithTraceParent_ContinuesProducerTraceAsync()
    {
        // Arrange
        using var queue = GetSampleWorkItemQueue(retries: 0, retryDelay: TimeSpan.Zero);
        await queue.DeleteQueueAsync();
        using var collector = new ActivityCollector();
        var traceId = ActivityTraceId.CreateRandom();
        var spanId = ActivitySpanId.CreateRandom();

        await queue.EnqueueAsync(new SampleQueueWorkItem { Created = DateTime.UtcNow, Path = "somepath" }, new QueueEntryOptions
        {
            CorrelationId = "external-correlation",
            Properties = new Dictionary<string, string> { { "traceparent", $"00-{traceId.ToHexString()}-{spanId.ToHexString()}-01" } }
        });

        // Act
        var job = new SampleQueueJob(queue, loggerFactory: Log);
        await job.RunAsync();

        // Assert
        var activity = await collector.WaitForStoppedAsync(a => a.OperationName == "ProcessQueueEntry" && a.TraceId == traceId);
        Assert.Equal(spanId, activity.ParentSpanId);
        Assert.True(activity.HasRemoteParent);
    }

    public virtual async Task RunAsync_WithTraceParent_LinksDequeueActivityAsync()
    {
        // Arrange
        using var queue = GetSampleWorkItemQueue(retries: 0, retryDelay: TimeSpan.Zero);
        await queue.DeleteQueueAsync();
        using var collector = new ActivityCollector();
        var traceId = ActivityTraceId.CreateRandom();
        var spanId = ActivitySpanId.CreateRandom();

        await queue.EnqueueAsync(new SampleQueueWorkItem { Created = DateTime.UtcNow, Path = "somepath" }, new QueueEntryOptions
        {
            Properties = new Dictionary<string, string> { { "traceparent", $"00-{traceId.ToHexString()}-{spanId.ToHexString()}-01" } }
        });

        // Act
        var job = new SampleQueueJob(queue, loggerFactory: Log);
        await job.RunAsync();

        // Assert
        var activity = await collector.WaitForStoppedAsync(a => a.OperationName == "ProcessQueueEntry" && a.TraceId == traceId);
        var dequeue = await collector.WaitForStoppedAsync(a => a.OperationName == "DequeueQueueEntry" && a.SpanId != default && activity.Links.Any(l => l.Context.SpanId == a.SpanId));
        Assert.Equal(ActivityKind.Consumer, activity.Kind);
        Assert.Contains(activity.Links, l => l.Context.TraceId == traceId && l.Context.SpanId == spanId);
        Assert.Contains(activity.Links, l => l.Context.SpanId == dequeue.SpanId);
        Assert.Equal("process", activity.GetTagItem("messaging.operation.type"));
        Assert.Equal(ExpectedMessagingSystem, activity.GetTagItem("messaging.system.name"));
        Assert.NotNull(activity.GetTagItem("messaging.destination.name"));
    }
}
