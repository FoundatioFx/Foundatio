using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Exceptionless;
using Foundatio.AsyncEx;
using Foundatio.Caching;
using Foundatio.Jobs;
using Foundatio.Lock;
using Foundatio.Messaging;
using Foundatio.Queues;
using Foundatio.Serializer;
using Foundatio.Tests.Extensions;
using Foundatio.Tests.Serializer;
using Foundatio.Tests.Utility;
using Foundatio.Utility;
using Foundatio.Xunit;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Foundatio.Tests.Queue;

public abstract class QueueTestBase : TestWithLoggingBase
{
    protected QueueTestBase(ITestOutputHelper output) : base(output)
    {
        Log.SetLogLevel<InMemoryCacheClient>(LogLevel.Debug);
        Log.SetLogLevel<ScheduledTimer>(LogLevel.Debug);
    }

    protected virtual IQueue<SimpleWorkItem>? GetQueue(int retries = 1, TimeSpan? workItemTimeout = null, TimeSpan? retryDelay = null, int[]? retryMultipliers = null, int deadLetterMaxItems = 100, bool runQueueMaintenance = true, TimeProvider? timeProvider = null, ISerializer? serializer = null, Func<SimpleWorkItem, string?>? groupIdResolver = null)
    {
        return null;
    }

    protected virtual async Task CleanupQueueAsync(IQueue<SimpleWorkItem> queue)
    {
        if (queue == null)
            return;

        try
        {
            await queue.DeleteQueueAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error cleaning up queue: {Message}", ex.Message);
        }
        finally
        {
            queue.Dispose();
        }
    }

    protected bool _assertStats = true;

    /// <summary>
    /// The <c>messaging.system.name</c> tag value the provider under test is expected to report.
    /// </summary>
    protected virtual string ExpectedMessagingSystem => "foundatio";

    public virtual async Task CanQueueAndDequeueWorkItemAsync()
    {
        using var queue = GetQueue();
        if (queue == null)
            return;

        using var metrics = new InMemoryMetrics(FoundatioDiagnostics.Meter.Name, _logger);

        try
        {
            await queue.DeleteQueueAsync();
            await AssertEmptyQueueAsync(queue);

            await queue.EnqueueAsync(new SimpleWorkItem
            {
                Data = "Hello",
                SubMetricName = "myitem"
            });
            Assert.Equal(1, (await queue.GetQueueStatsAsync()).Enqueued);

            var workItem = await queue.DequeueAsync(TimeSpan.Zero);
            Assert.NotNull(workItem?.Value);
            Assert.Equal("Hello", workItem.Value.Data);
            if (_assertStats)
                Assert.Equal(1, (await queue.GetQueueStatsAsync()).Dequeued);

            await workItem.CompleteAsync();
            Assert.False(workItem.IsAbandoned);
            Assert.True(workItem.IsCompleted);

            metrics.RecordObservableInstruments();
            if (_assertStats)
            {
                var stats = await queue.GetQueueStatsAsync();
                Assert.Equal(1, stats.Completed);
                Assert.Equal(0, stats.Queued);

                Assert.Equal(1, metrics.Sum<long>("foundatio.simpleworkitem.enqueued"));
                Assert.Equal(1, metrics.Sum<long>("foundatio.simpleworkitem.dequeued"));
                Assert.Equal(1, metrics.Sum<long>("foundatio.simpleworkitem.completed"));

                Assert.Equal(0, metrics.Value<long>("foundatio.simpleworkitem.count"));
                Assert.Equal(0, metrics.Value<long>("foundatio.simpleworkitem.working"));
                Assert.Equal(0, metrics.Value<long>("foundatio.simpleworkitem.deadletter"));

                Assert.Equal(1, metrics.Sum<long>("foundatio.simpleworkitem.myitem.enqueued"));
                Assert.Equal(1, metrics.Sum<long>("foundatio.simpleworkitem.myitem.dequeued"));
                Assert.Equal(1, metrics.Sum<long>("foundatio.simpleworkitem.myitem.completed"));
            }
        }
        finally
        {
            await CleanupQueueAsync(queue);
        }
    }

    public virtual async Task CanQueueAndDequeueWorkItemWithDelayAsync()
    {
        using var queue = GetQueue();
        if (queue == null)
            return;

        using var metrics = new InMemoryMetrics(FoundatioDiagnostics.Meter.Name, _logger);

        try
        {
            await queue.DeleteQueueAsync();
            await AssertEmptyQueueAsync(queue);

            await queue.EnqueueAsync(new SimpleWorkItem
            {
                Data = "Hello"
            }, new QueueEntryOptions { DeliveryDelay = TimeSpan.FromSeconds(1) });
            Assert.Equal(1, (await queue.GetQueueStatsAsync()).Enqueued);

            var workItem = await queue.DequeueAsync(TimeSpan.Zero);
            Assert.Null(workItem);

            workItem = await queue.DequeueAsync(TimeSpan.FromSeconds(2));
            Assert.NotNull(workItem?.Value);
            Assert.Equal("Hello", workItem.Value.Data);
            if (_assertStats)
                Assert.Equal(1, (await queue.GetQueueStatsAsync()).Dequeued);

            await workItem.CompleteAsync();
            Assert.False(workItem.IsAbandoned);
            Assert.True(workItem.IsCompleted);

            if (_assertStats)
            {
                var stats = await queue.GetQueueStatsAsync();
                Assert.Equal(1, stats.Completed);
                Assert.Equal(0, stats.Queued);

                metrics.RecordObservableInstruments();
                Assert.Equal(1, metrics.Sum<long>("foundatio.simpleworkitem.enqueued"));
                Assert.Equal(1, metrics.Sum<long>("foundatio.simpleworkitem.dequeued"));
                Assert.Equal(1, metrics.Sum<long>("foundatio.simpleworkitem.completed"));

                Assert.Equal(0, metrics.Value<long>("foundatio.simpleworkitem.count"));
                Assert.Equal(0, metrics.Value<long>("foundatio.simpleworkitem.working"));
                Assert.Equal(0, metrics.Value<long>("foundatio.simpleworkitem.deadletter"));
            }
        }
        finally
        {
            await CleanupQueueAsync(queue);
        }
    }

    public virtual async Task CanUseQueueOptionsAsync()
    {
        using var queue = GetQueue(retryDelay: TimeSpan.Zero);
        if (queue == null)
            return;

        using var metrics = new InMemoryMetrics(FoundatioDiagnostics.Meter.Name, _logger);

        try
        {
            using var listener = new ActivityListener
            {
                ShouldListenTo = s => s.Name == "Foundatio",
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStarted = activity => _logger.LogInformation("Start: {DisplayName}", activity.DisplayName),
                ActivityStopped = activity => _logger.LogInformation("Stop: {DisplayName}", activity.DisplayName)
            };

            Activity.Current = new Activity("Parent");

            ActivitySource.AddActivityListener(listener);

            await queue.DeleteQueueAsync();
            await AssertEmptyQueueAsync(queue);

            await queue.EnqueueAsync(new SimpleWorkItem
            {
                Data = "Hello"
            }, new QueueEntryOptions
            {
                CorrelationId = "123+456",
                Properties = new Dictionary<string, string> {
                    { "hey", "now" }
                }
            });
            Assert.Equal(1, (await queue.GetQueueStatsAsync()).Enqueued);

            var workItem = await queue.DequeueAsync(TimeSpan.Zero);
            Assert.NotNull(workItem?.Value);
            Assert.Equal("Hello", workItem.Value.Data);
            Assert.Equal("123+456", workItem.CorrelationId);
            Assert.Single(workItem.Properties, i => !TraceContext.IsTraceContextKey(i.Key));
            Assert.Contains(workItem.Properties, i => i.Key == "hey" && i.Value.ToString() == "now");
            if (_assertStats)
            {
                Assert.Equal(1, (await queue.GetQueueStatsAsync()).Dequeued);
                Assert.Equal(1, metrics.Sum<long>("foundatio.simpleworkitem.dequeued"));
            }

            await workItem.AbandonAsync();
            Assert.True(workItem.IsAbandoned);
            Assert.False(workItem.IsCompleted);
            await Task.Delay(100, TestCancellationToken);

            if (_assertStats)
            {
                var stats = await queue.GetQueueStatsAsync();
                Assert.Equal(1, stats.Abandoned);
                Assert.Equal(0, stats.Completed);
                Assert.Equal(1, stats.Queued);

                metrics.RecordObservableInstruments();
                Assert.Equal(0, metrics.Sum<long>("foundatio.simpleworkitem.completed"));
                Assert.Equal(1, metrics.Sum<long>("foundatio.simpleworkitem.abandoned"));
                Assert.Equal(1, metrics.Value<long>("foundatio.simpleworkitem.count"));
            }

            workItem = await queue.DequeueAsync(TimeSpan.FromSeconds(10));
            Assert.NotNull(workItem?.Value);
            Assert.Equal("Hello", workItem.Value.Data);
            Assert.Equal("123+456", workItem.CorrelationId);
            Assert.Equal(2, workItem.Attempts);
            Assert.Single(workItem.Properties, i => !TraceContext.IsTraceContextKey(i.Key));
            Assert.Contains(workItem.Properties, i => i.Key == "hey" && i.Value.ToString() == "now");
        }
        finally
        {
            await CleanupQueueAsync(queue);
        }
    }

    public virtual async Task CanDiscardDuplicateQueueEntriesAsync()
    {
        using var queue = GetQueue();
        if (queue == null)
            return;

        using var metrics = new InMemoryMetrics(FoundatioDiagnostics.Meter.Name, _logger);

        try
        {
            await queue.DeleteQueueAsync();
            await AssertEmptyQueueAsync(queue);
            queue.AttachBehavior(new DuplicateDetectionQueueBehavior<SimpleWorkItem>(new InMemoryCacheClient(o => o.LoggerFactory(Log)), Log));

            await queue.EnqueueAsync(new SimpleWorkItem
            {
                Data = "Hello",
                UniqueIdentifier = "123"
            });
            if (_assertStats)
            {
                var stats = await queue.GetQueueStatsAsync();
                Assert.Equal(1, stats.Enqueued);
                Assert.Equal(1, metrics.Sum<long>("foundatio.simpleworkitem.enqueued"));
            }

            await queue.EnqueueAsync(new SimpleWorkItem
            {
                Data = "Hello",
                UniqueIdentifier = "123"
            });
            if (_assertStats)
            {
                var stats = await queue.GetQueueStatsAsync();
                Assert.Equal(1, stats.Enqueued);
                Assert.Equal(1, metrics.Sum<long>("foundatio.simpleworkitem.enqueued"));
            }

            var workItem = await queue.DequeueAsync(TimeSpan.Zero);
            Assert.NotNull(workItem?.Value);
            Assert.Equal("Hello", workItem.Value.Data);
            if (_assertStats)
            {
                var stats = await queue.GetQueueStatsAsync();
                Assert.Equal(1, stats.Dequeued);
                Assert.Equal(1, metrics.Sum<long>("foundatio.simpleworkitem.dequeued"));
            }

            await queue.EnqueueAsync(new SimpleWorkItem
            {
                Data = "Hello",
                UniqueIdentifier = "123"
            });
            if (_assertStats)
            {
                var stats = await queue.GetQueueStatsAsync();
                Assert.Equal(2, stats.Enqueued);
                Assert.Equal(2, metrics.Sum<long>("foundatio.simpleworkitem.enqueued"));
            }

            await workItem.CompleteAsync();
            Assert.False(workItem.IsAbandoned);
            Assert.True(workItem.IsCompleted);
            if (_assertStats)
            {
                var stats = await queue.GetQueueStatsAsync();
                Assert.Equal(2, stats.Enqueued);
                Assert.Equal(1, stats.Dequeued);
                Assert.Equal(1, stats.Completed);
                Assert.Equal(0, stats.Abandoned);

                Assert.Equal(1, stats.Queued);
                Assert.Equal(0, stats.Working);
                Assert.Equal(0, stats.Deadletter);
                Assert.Equal(0, stats.Errors);
                Assert.Equal(0, stats.Timeouts);

                metrics.RecordObservableInstruments();
                Assert.Equal(2, metrics.Sum<long>("foundatio.simpleworkitem.enqueued"));
                Assert.Equal(1, metrics.Sum<long>("foundatio.simpleworkitem.dequeued"));
                Assert.Equal(1, metrics.Sum<long>("foundatio.simpleworkitem.completed"));
                Assert.Equal(0, metrics.Sum<long>("foundatio.simpleworkitem.abandoned"));

                Assert.Equal(1, metrics.Value<long>("foundatio.simpleworkitem.count"));
                Assert.Equal(0, metrics.Value<long>("foundatio.simpleworkitem.working"));
                Assert.Equal(0, metrics.Value<long>("foundatio.simpleworkitem.deadletter"));
            }
        }
        finally
        {
            await CleanupQueueAsync(queue);
        }
    }

    public virtual async Task DuplicateDetection_WithDifferentIdentifiers_AcceptsBothItemsAsync()
    {
        using var queue = GetQueue();
        if (queue == null)
            return;

        try
        {
            await queue.DeleteQueueAsync();
            await AssertEmptyQueueAsync(queue);
            queue.AttachBehavior(new DuplicateDetectionQueueBehavior<SimpleWorkItem>(new InMemoryCacheClient(o => o.LoggerFactory(Log)), Log));

            // Act
            await queue.EnqueueAsync(new SimpleWorkItem { Data = "First", UniqueIdentifier = "aaa" });
            await queue.EnqueueAsync(new SimpleWorkItem { Data = "Second", UniqueIdentifier = "bbb" });

            // Assert
            if (_assertStats)
            {
                var stats = await queue.GetQueueStatsAsync();
                Assert.Equal(2, stats.Enqueued);
            }
        }
        finally
        {
            await CleanupQueueAsync(queue);
        }
    }

    public virtual async Task DuplicateDetection_WithExpiredWindow_AcceptsDuplicateAsync()
    {
        using var queue = GetQueue();
        if (queue == null)
            return;

        try
        {
            await queue.DeleteQueueAsync();
            await AssertEmptyQueueAsync(queue);
            queue.AttachBehavior(new DuplicateDetectionQueueBehavior<SimpleWorkItem>(
                new InMemoryCacheClient(o => o.LoggerFactory(Log)), Log, detectionWindow: TimeSpan.FromMilliseconds(100)));

            // Act - enqueue first item
            await queue.EnqueueAsync(new SimpleWorkItem { Data = "Hello", UniqueIdentifier = "abc" });
            if (_assertStats)
            {
                var stats = await queue.GetQueueStatsAsync();
                Assert.Equal(1, stats.Enqueued);
            }

            // Act - wait for detection window to expire, then enqueue same identifier
            await Task.Delay(250);
            await queue.EnqueueAsync(new SimpleWorkItem { Data = "Hello", UniqueIdentifier = "abc" });

            // Assert
            if (_assertStats)
            {
                var stats = await queue.GetQueueStatsAsync();
                Assert.Equal(2, stats.Enqueued);
            }
        }
        finally
        {
            await CleanupQueueAsync(queue);
        }
    }

    public virtual async Task DuplicateDetection_WithNullIdentifier_AcceptsAllItemsAsync()
    {
        using var queue = GetQueue();
        if (queue == null)
            return;

        try
        {
            await queue.DeleteQueueAsync();
            await AssertEmptyQueueAsync(queue);
            queue.AttachBehavior(new DuplicateDetectionQueueBehavior<SimpleWorkItem>(new InMemoryCacheClient(o => o.LoggerFactory(Log)), Log));

            // Act
            await queue.EnqueueAsync(new SimpleWorkItem { Data = "Hello", UniqueIdentifier = null });
            await queue.EnqueueAsync(new SimpleWorkItem { Data = "Hello", UniqueIdentifier = null });

            // Assert
            if (_assertStats)
            {
                var stats = await queue.GetQueueStatsAsync();
                Assert.Equal(2, stats.Enqueued);
            }
        }
        finally
        {
            await CleanupQueueAsync(queue);
        }
    }

    public virtual async Task VerifyRetryAttemptsAsync()
    {
        const int retryCount = 2;
        using var queue = GetQueue(retryCount, TimeSpan.FromSeconds(1), TimeSpan.Zero, [1]);
        if (queue == null)
            return;

        await VerifyRetryAttemptsImplAsync(queue, retryCount, TimeSpan.FromSeconds(10));
    }

    public virtual async Task VerifyDelayedRetryAttemptsAsync()
    {
        const int retryCount = 2;
        using var queue = GetQueue(retryCount, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1), [1]);
        if (queue == null)
            return;

        await VerifyRetryAttemptsImplAsync(queue, retryCount, TimeSpan.FromSeconds(30));
    }

    private async Task VerifyRetryAttemptsImplAsync(IQueue<SimpleWorkItem> queue, int retryCount, TimeSpan waitTime)
    {
        using var cancellationTokenSource = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        try
        {
            await queue.DeleteQueueAsync();
            await AssertEmptyQueueAsync(queue);

            using var metrics = new InMemoryMetrics(FoundatioDiagnostics.Meter.Name, _logger);

            var countdown = new AsyncCountdownEvent(retryCount + 1);
            int attempts = 0;

            await queue.StartWorkingAsync(async w =>
            {
                Interlocked.Increment(ref attempts);
                _logger.LogInformation("Starting Attempt {Attempt} to work on queue item", attempts);
                Assert.NotNull(w.Value);
                Assert.Equal("Hello", w.Value.Data);

                var queueEntryMetadata = (IQueueEntryMetadata)w;
                Assert.Equal(attempts, queueEntryMetadata.Attempts);

                await w.AbandonAsync();
                countdown.Signal();

                _logger.LogInformation("Finished Attempt {Attempt} to work on queue item, Metadata Attempts: {QueueEntryAttempts}", attempts, queueEntryMetadata.Attempts);
            }, cancellationToken: cancellationTokenSource.Token);

            await queue.EnqueueAsync(new SimpleWorkItem
            {
                Data = "Hello"
            });

            await countdown.WaitAsync(waitTime);
            Assert.Equal(0, countdown.CurrentCount);

            if (_assertStats)
            {
                var stats = await queue.GetQueueStatsAsync();
                Assert.Equal(retryCount + 1, attempts);
                Assert.Equal(0, stats.Completed);
                Assert.Equal(0, stats.Queued);
                Assert.Equal(0, stats.Errors);
                Assert.Equal(retryCount + 1, stats.Dequeued);
                Assert.Equal(retryCount + 1, stats.Abandoned);

                metrics.RecordObservableInstruments();
                Assert.Equal(retryCount + 1, metrics.Sum<long>("foundatio.simpleworkitem.dequeued"));
                Assert.Equal(0, metrics.Sum<long>("foundatio.simpleworkitem.completed"));
                Assert.Equal(retryCount + 1, metrics.Sum<long>("foundatio.simpleworkitem.abandoned"));

                Assert.Equal(0, metrics.Value<long>("foundatio.simpleworkitem.count"));
            }
        }
        finally
        {
            await cancellationTokenSource.CancelAsync();
            await CleanupQueueAsync(queue);
        }
    }

    /// <summary>
    /// When a cancelled token is passed into Dequeue, it will only try to dequeue one time and then exit.
    /// </summary>
    /// <returns></returns>
    public virtual async Task CanDequeueWithCancelledTokenAsync()
    {
        using var queue = GetQueue();
        if (queue == null)
            return;

        using var metrics = new InMemoryMetrics(FoundatioDiagnostics.Meter.Name, _logger);

        try
        {
            await queue.DeleteQueueAsync();
            await AssertEmptyQueueAsync(queue);

            await queue.EnqueueAsync(new SimpleWorkItem
            {
                Data = "Hello"
            });
            if (_assertStats)
            {
                Assert.Equal(1, (await queue.GetQueueStatsAsync()).Enqueued);
                Assert.Equal(1, metrics.Sum<long>("foundatio.simpleworkitem.enqueued"));
            }

            var workItem = await queue.DequeueAsync(new CancellationToken(true));
            Assert.NotNull(workItem?.Value);
            Assert.Equal("Hello", workItem.Value.Data);
            Assert.Equal(1, (await queue.GetQueueStatsAsync()).Dequeued);

            // TODO: We should verify that only one retry occurred.
            await workItem.CompleteAsync();

            if (_assertStats)
            {
                var stats = await queue.GetQueueStatsAsync();
                Assert.Equal(1, stats.Completed);
                Assert.Equal(0, stats.Queued);
                Assert.Equal(1, metrics.Sum<long>("foundatio.simpleworkitem.completed"));
            }
        }
        finally
        {
            await CleanupQueueAsync(queue);
        }
    }

    public virtual async Task CanDequeueEfficientlyAsync()
    {
        const int iterations = 100;

        using var queue = GetQueue(runQueueMaintenance: false);
        if (queue == null)
            return;

        try
        {
            await queue.DeleteQueueAsync();
            await AssertEmptyQueueAsync(queue);
            await queue.EnqueueAsync(new SimpleWorkItem { Data = "Initialize queue to create more accurate metrics" });
            Assert.NotNull(await queue.DequeueAsync(TimeSpan.FromSeconds(1)));

            using var metrics = new InMemoryMetrics(FoundatioDiagnostics.Meter.Name, _logger);

            _ = Task.Run(async () =>
            {
                _logger.LogTrace("Starting enqueue loop");
                for (int index = 0; index < iterations; index++)
                {
                    await Task.Delay(RandomData.GetInt(10, 30));
                    await queue.EnqueueAsync(new SimpleWorkItem { Data = "Hello" });
                }
                _logger.LogTrace("Finished enqueuing");
            });

            _logger.LogTrace("Starting dequeue loop");
            for (int index = 0; index < iterations; index++)
            {
                var item = await queue.DequeueAsync(TimeSpan.FromSeconds(3));
                Assert.NotNull(item);
                await item.CompleteAsync();
            }
            _logger.LogTrace("Finished dequeuing");

            Assert.InRange(metrics.Avg<double>("foundatio.simpleworkitem.queuetime"), 0, 100);
        }
        finally
        {
            await CleanupQueueAsync(queue);
        }
    }

    public virtual async Task CanResumeDequeueEfficientlyAsync()
    {
        const int iterations = 10;

        using var queue = GetQueue(runQueueMaintenance: false);
        if (queue == null)
            return;

        try
        {
            using var metrics = new InMemoryMetrics(FoundatioDiagnostics.Meter.Name, _logger);

            await queue.DeleteQueueAsync();
            await AssertEmptyQueueAsync(queue);

            for (int index = 0; index < iterations; index++)
                await queue.EnqueueAsync(new SimpleWorkItem { Data = "Hello" });

            using var secondQueue = GetQueue(runQueueMaintenance: false);
            Assert.NotNull(secondQueue);

            _logger.LogTrace("Starting dequeue loop");
            for (int index = 0; index < iterations; index++)
            {
                _logger.LogTrace("[{Index}] Calling Dequeue", index);
                var item = await secondQueue.DequeueAsync(TimeSpan.FromSeconds(3));
                Assert.NotNull(item);
                await item.CompleteAsync();
            }

            metrics.RecordObservableInstruments();
            Assert.InRange(metrics.Avg<double>("foundatio.simpleworkitem.queuetime"), 0, 100);
        }
        finally
        {
            await CleanupQueueAsync(queue);
        }
    }

    public virtual async Task CanQueueAndDequeueMultipleWorkItemsAsync()
    {
        using var queue = GetQueue();
        if (queue == null)
            return;

        try
        {
            using var metrics = new InMemoryMetrics(FoundatioDiagnostics.Meter.Name, _logger);

            await queue.DeleteQueueAsync();
            await AssertEmptyQueueAsync(queue);

            const int workItemCount = 25;
            for (int i = 0; i < workItemCount; i++)
            {
                await queue.EnqueueAsync(new SimpleWorkItem
                {
                    Data = "Hello"
                });
            }
            metrics.RecordObservableInstruments();
            Assert.Equal(workItemCount, metrics.Value<long>("foundatio.simpleworkitem.count"));
            Assert.Equal(workItemCount, (await queue.GetQueueStatsAsync()).Queued);

            var sw = Stopwatch.StartNew();
            for (int i = 0; i < workItemCount; i++)
            {
                var workItem = await queue.DequeueAsync(TimeSpan.FromSeconds(5));
                Assert.NotNull(workItem?.Value);
                Assert.Equal("Hello", workItem.Value.Data);
                await workItem.CompleteAsync();
            }
            sw.Stop();
            _logger.LogTrace("Time {Elapsed:g}", sw.Elapsed);
            Assert.InRange(sw.Elapsed.TotalSeconds, 0, 5);

            if (_assertStats)
            {
                var stats = await queue.GetQueueStatsAsync();
                Assert.Equal(workItemCount, stats.Dequeued);
                Assert.Equal(workItemCount, stats.Completed);
                Assert.Equal(0, stats.Queued);
            }
        }
        finally
        {
            await CleanupQueueAsync(queue);
        }
    }

    public virtual async Task WillNotWaitForItemAsync()
    {
        using var queue = GetQueue();
        if (queue == null)
            return;

        try
        {
            await queue.DeleteQueueAsync();
            await AssertEmptyQueueAsync(queue);

            var sw = Stopwatch.StartNew();
            var workItem = await queue.DequeueAsync(TimeSpan.Zero);
            sw.Stop();
            _logger.LogTrace("Time {Elapsed:g}", sw.Elapsed);
            Assert.Null(workItem);
            Assert.InRange(sw.Elapsed.TotalMilliseconds, 0, 100);
        }
        finally
        {
            await CleanupQueueAsync(queue);
        }
    }

    public virtual async Task WillWaitForItemAsync()
    {
        using var queue = GetQueue();
        if (queue == null)
            return;

        try
        {
            await queue.DeleteQueueAsync();
            await AssertEmptyQueueAsync(queue);

            var sw = Stopwatch.StartNew();
            var workItem = await queue.DequeueAsync(TimeSpan.FromMilliseconds(100));
            sw.Stop();
            _logger.LogTrace("Time {Elapsed:g}", sw.Elapsed);
            Assert.Null(workItem);
            Assert.InRange(sw.Elapsed, TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(5000));

            _ = Task.Run(async () =>
            {
                await Task.Delay(500);
                await queue.EnqueueAsync(new SimpleWorkItem
                {
                    Data = "Hello"
                });
            });

            sw.Restart();
            workItem = await queue.DequeueAsync(TimeSpan.FromSeconds(10));
            sw.Stop();
            _logger.LogTrace("Time {Elapsed:g}", sw.Elapsed);
            Assert.True(sw.Elapsed > TimeSpan.FromMilliseconds(400));
            Assert.NotNull(workItem);
            await workItem.CompleteAsync();

        }
        finally
        {
            await CleanupQueueAsync(queue);
        }
    }

    public virtual async Task DequeueAsync_AfterAbandonWithMutatedValue_ReturnsOriginalValueAsync()
    {
        using var queue = GetQueue(retries: 1, retryDelay: TimeSpan.Zero);
        if (queue == null)
            return;

        using var metrics = new InMemoryMetrics(FoundatioDiagnostics.Meter.Name, _logger);

        try
        {
            await queue.DeleteQueueAsync();
            await AssertEmptyQueueAsync(queue);

            await queue.EnqueueAsync(new SimpleWorkItem { Data = "Hello" });

            // Act: first dequeue, mutate, abandon
            var workItem = await queue.DequeueAsync(TimeSpan.FromSeconds(5));
            Assert.NotNull(workItem?.Value);
            Assert.Equal("Hello", workItem.Value.Data);

            workItem.Value.Data = "Mutated";
            Assert.True(await metrics.WaitForCounterAsync<long>("foundatio.simpleworkitem.abandoned", () => workItem.AbandonAsync(), cancellationToken: TestCancellationToken));

            // Assert: original entry retains abandoned state after abandon
            Assert.True(workItem.IsAbandoned);
            Assert.False(workItem.IsCompleted);

            // Assert: verify stats after abandon
            if (_assertStats)
            {
                var stats = await queue.GetQueueStatsAsync();
                Assert.Equal(1, stats.Queued);
                Assert.Equal(1, stats.Dequeued);
                Assert.Equal(1, stats.Abandoned);
                Assert.Equal(0, stats.Completed);
            }

            // Act: second dequeue (retry) should have pristine value
            var retryItem = await queue.DequeueAsync(TimeSpan.FromSeconds(5));
            Assert.NotNull(retryItem?.Value);
            Assert.Equal("Hello", retryItem.Value.Data);

            // Assert: retry entry has fresh state, original entry is still abandoned
            Assert.False(retryItem.IsAbandoned);
            Assert.False(retryItem.IsCompleted);
            Assert.True(workItem.IsAbandoned);

            Assert.True(await metrics.WaitForCounterAsync<long>("foundatio.simpleworkitem.completed", () => retryItem.CompleteAsync(), cancellationToken: TestCancellationToken));

            // Assert: final entry states
            Assert.True(retryItem.IsCompleted);
            Assert.False(retryItem.IsAbandoned);
            Assert.True(workItem.IsAbandoned);
            Assert.False(workItem.IsCompleted);

            // Assert: verify final stats
            if (_assertStats)
            {
                var stats = await queue.GetQueueStatsAsync();
                Assert.Equal(0, stats.Queued);
                Assert.Equal(2, stats.Dequeued);
                Assert.Equal(1, stats.Abandoned);
                Assert.Equal(1, stats.Completed);
            }
        }
        finally
        {
            await CleanupQueueAsync(queue);
        }
    }

    public virtual async Task DequeueWaitWillGetSignaledAsync()
    {
        using var queue = GetQueue();
        if (queue == null)
            return;

        try
        {
            await queue.DeleteQueueAsync();
            await AssertEmptyQueueAsync(queue);

            _ = Task.Run(async () =>
            {
                await Task.Delay(250);
                await queue.EnqueueAsync(new SimpleWorkItem
                {
                    Data = "Hello"
                });
            });

            var sw = Stopwatch.StartNew();
            var workItem = await queue.DequeueAsync(TimeSpan.FromSeconds(2));
            sw.Stop();
            _logger.LogTrace("Time {Elapsed:g}", sw.Elapsed);
            Assert.NotNull(workItem);
            Assert.InRange(sw.Elapsed.TotalSeconds, 0, 2);
        }
        finally
        {
            await CleanupQueueAsync(queue);
        }
    }

    public virtual async Task CanUseQueueWorkerAsync()
    {
        using var queue = GetQueue();
        if (queue == null)
            return;

        using var cancellationTokenSource = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            await queue.DeleteQueueAsync();
            await AssertEmptyQueueAsync(queue);

            var resetEvent = new AsyncManualResetEvent(false);
            await queue.StartWorkingAsync(async w =>
            {
                Assert.NotNull(w.Value);
                Assert.Equal("Hello", w.Value.Data);
                await w.CompleteAsync();
                resetEvent.Set();
            }, cancellationToken: cancellationTokenSource.Token);

            await queue.EnqueueAsync(new SimpleWorkItem
            {
                Data = "Hello"
            });

            await resetEvent.WaitAsync();
            if (_assertStats)
            {
                var stats = await queue.GetQueueStatsAsync();
                Assert.Equal(1, stats.Completed);
                Assert.Equal(0, stats.Queued);
                Assert.Equal(0, stats.Errors);
            }
        }
        finally
        {
            await cancellationTokenSource.CancelAsync();
            await CleanupQueueAsync(queue);
        }
    }

    public virtual async Task CanHandleErrorInWorkerAsync()
    {
        using var queue = GetQueue(retries: 0);
        if (queue == null)
            return;

        using var cancellationTokenSource = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            await queue.DeleteQueueAsync();
            await AssertEmptyQueueAsync(queue);

            await queue.StartWorkingAsync(w =>
            {
                _logger.LogDebug("WorkAction");
                Assert.NotNull(w.Value);
                Assert.Equal("Hello", w.Value.Data);
                throw new Exception();
            }, cancellationToken: cancellationTokenSource.Token);

            var resetEvent = new AsyncManualResetEvent(false);
            using (queue.Abandoned.AddSyncHandler((o, args) => resetEvent.Set()))
            {
                await queue.EnqueueAsync(new SimpleWorkItem { Data = "Hello" });
                await resetEvent.WaitAsync(TimeSpan.FromSeconds(200));

                await Task.Delay(100, TestCancellationToken); // give time for the stats to reflect the changes.

                if (_assertStats)
                {
                    var stats = await queue.GetQueueStatsAsync();
                    _logger.LogInformation("Completed: {Completed} Errors: {Errors} Deadletter: {Deadletter} Working: {Working} ", stats.Completed, stats.Errors, stats.Deadletter, stats.Working);
                    Assert.Equal(0, stats.Completed);
                    Assert.Equal(1, stats.Errors);
                    Assert.Equal(1, stats.Deadletter);
                }
            }
        }
        finally
        {
            await cancellationTokenSource.CancelAsync();
            await CleanupQueueAsync(queue);
        }
    }

    public virtual async Task StartWorkingAsync_WhenAbandonThrows_KeepsWorkingAsync()
    {
        // Arrange
        using var queue = GetQueue(retries: 0, retryDelay: TimeSpan.Zero);
        if (queue is null)
            return;

        using var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(TestCancellationToken);
        cancellationTokenSource.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            await queue.DeleteQueueAsync();
            await AssertEmptyQueueAsync(queue);

            int abandonedCount = 0;
            var abandonFailed = new AsyncManualResetEvent(false);
            using var abandonedHandler = queue.Abandoned.AddSyncHandler((_, _) =>
            {
                if (Interlocked.Increment(ref abandonedCount) == 1)
                {
                    abandonFailed.Set();
                    throw new InvalidOperationException("Simulated abandon failure");
                }
            });

            var processedSecond = new AsyncManualResetEvent(false);
            using var completedHandler = queue.Completed.AddSyncHandler((_, args) =>
            {
                if (String.Equals(args.Entry.Value.Data, "Second", StringComparison.Ordinal))
                    processedSecond.Set();
            });

            // Act
            await queue.StartWorkingAsync((entry, _) =>
            {
                if (String.Equals(entry.Value.Data, "First", StringComparison.Ordinal))
                    throw new InvalidOperationException("Simulated handler failure");

                return Task.CompletedTask;
            }, autoComplete: true, cancellationToken: cancellationTokenSource.Token);

            await queue.EnqueueAsync(new SimpleWorkItem { Data = "First" });
            await abandonFailed.WaitAsync(cancellationTokenSource.Token);
            await queue.EnqueueAsync(new SimpleWorkItem { Data = "Second" });

            await processedSecond.WaitAsync(cancellationTokenSource.Token);

            // Assert
            Assert.True(abandonedCount >= 1);
        }
        finally
        {
            await cancellationTokenSource.CancelAsync();
            await CleanupQueueAsync(queue);
        }
    }

    public virtual async Task StartWorkingAsync_WhenCancelled_StopsWithoutWorkerErrorsAsync()
    {
        // Arrange
        using var queue = GetQueue(retries: 0);
        if (queue is null)
            return;

        try
        {
            await queue.DeleteQueueAsync();
            await AssertEmptyQueueAsync(queue);

            int handlerCalls = 0;
            using var workerCancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(TestCancellationToken);

            // Act
            await queue.StartWorkingAsync((_, _) =>
            {
                Interlocked.Increment(ref handlerCalls);
                return Task.CompletedTask;
            }, autoComplete: true, cancellationToken: workerCancellationTokenSource.Token);

            await Task.Delay(TimeSpan.FromMilliseconds(500), TestCancellationToken);
            await workerCancellationTokenSource.CancelAsync();
            await Task.Delay(TimeSpan.FromSeconds(1), TestCancellationToken);

            await queue.EnqueueAsync(new SimpleWorkItem { Data = "Hello" });
            await Task.Delay(TimeSpan.FromSeconds(2), TestCancellationToken);

            // Assert
            Assert.Equal(0, handlerCalls);
            if (_assertStats)
            {
                var stats = await queue.GetQueueStatsAsync();
                Assert.Equal(0, stats.Errors);
                Assert.Equal(1, stats.Queued);
            }
        }
        finally
        {
            await CleanupQueueAsync(queue);
        }
    }

    public virtual async Task StartWorkingAsync_WhenDequeueThrows_KeepsWorkingAsync()
    {
        // Arrange
        using var queue = GetQueue(retries: 1, retryDelay: TimeSpan.Zero);
        if (queue is null)
            return;

        using var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(TestCancellationToken);
        cancellationTokenSource.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            await queue.DeleteQueueAsync();
            await AssertEmptyQueueAsync(queue);

            int dequeuedCount = 0;
            using var dequeuedHandler = queue.Dequeued.AddSyncHandler((_, _) =>
            {
                if (Interlocked.Increment(ref dequeuedCount) == 1)
                    throw new InvalidOperationException("Simulated dequeue failure");
            });

            var processed = new AsyncManualResetEvent(false);
            using var completedHandler = queue.Completed.AddSyncHandler((_, _) => processed.Set());

            // Act
            await queue.StartWorkingAsync((_, _) => Task.CompletedTask, autoComplete: true, cancellationToken: cancellationTokenSource.Token);

            await queue.EnqueueAsync(new SimpleWorkItem { Data = "First" });
            await queue.EnqueueAsync(new SimpleWorkItem { Data = "Second" });

            await processed.WaitAsync(cancellationTokenSource.Token);

            // Assert
            Assert.True(dequeuedCount >= 2);
        }
        finally
        {
            await cancellationTokenSource.CancelAsync();
            await CleanupQueueAsync(queue);
        }
    }

    public virtual async Task WorkItemsWillTimeoutAsync()
    {
        using var queue = GetQueue(retryDelay: TimeSpan.Zero, workItemTimeout: TimeSpan.FromSeconds(1));
        if (queue == null)
            return;

        try
        {
            await queue.DeleteQueueAsync();
            await AssertEmptyQueueAsync(queue);

            await queue.EnqueueAsync(new SimpleWorkItem
            {
                Data = "Hello"
            });
            var workItem = await queue.DequeueAsync(TimeSpan.Zero);
            Assert.NotNull(workItem?.Value);
            Assert.Equal("Hello", workItem.Value.Data);

            var sw = Stopwatch.StartNew();
            if (_assertStats)
            {
                // wait for the entry to be auto abandoned
                do
                {
                    var stats = await queue.GetQueueStatsAsync();
                    if (stats.Abandoned > 0)
                        break;
                    await Task.Delay(1250);
                } while (sw.Elapsed < TimeSpan.FromSeconds(10));
            }

            // should throw because the item has already been auto abandoned
            if (_assertStats)
                await Assert.ThrowsAnyAsync<Exception>(async () => await workItem.CompleteAsync().AnyContext());

            sw = Stopwatch.StartNew();
            workItem = await queue.DequeueAsync(TimeSpan.FromSeconds(5));
            sw.Stop();
            _logger.LogTrace("Time {Elapsed:g}", sw.Elapsed);
            Assert.NotNull(workItem);
            await workItem.CompleteAsync();
            if (_assertStats)
                Assert.Equal(0, (await queue.GetQueueStatsAsync()).Queued);
        }
        finally
        {
            await CleanupQueueAsync(queue);
        }
    }

    public virtual async Task WorkItemsWillGetMovedToDeadletterAsync()
    {
        using var queue = GetQueue(retryDelay: TimeSpan.Zero);
        if (queue == null)
            return;

        try
        {
            await queue.DeleteQueueAsync();
            await AssertEmptyQueueAsync(queue);

            await queue.EnqueueAsync(new SimpleWorkItem
            {
                Data = "Hello"
            });
            var workItem = await queue.DequeueAsync(TimeSpan.Zero);
            Assert.NotNull(workItem?.Value);
            Assert.Equal("Hello", workItem.Value.Data);
            Assert.Equal(1, (await queue.GetQueueStatsAsync()).Dequeued);

            await workItem.AbandonAsync();
            Assert.Equal(1, (await queue.GetQueueStatsAsync()).Abandoned);

            // work item should be retried 1 time.
            workItem = await queue.DequeueAsync(TimeSpan.FromSeconds(5));
            Assert.NotNull(workItem?.Value);
            Assert.Equal("Hello", workItem.Value.Data);
            Assert.Equal(2, (await queue.GetQueueStatsAsync()).Dequeued);

            await workItem.AbandonAsync();

            if (_assertStats)
            {
                // work item should be moved to deadletter _queue after retries.
                var stats = await queue.GetQueueStatsAsync();
                Assert.Equal(1, stats.Deadletter);
                Assert.Equal(2, stats.Abandoned);
            }
        }
        finally
        {
            await CleanupQueueAsync(queue);
        }
    }

    public virtual async Task AbandonAsync_WhenRetriesExceeded_MovesToDeadletterAsync()
    {
        // Arrange
        const int retryCount = 1;
        using var queue = GetQueue(retryCount, retryDelay: TimeSpan.Zero);
        if (queue is null)
            return;

        try
        {
            await queue.DeleteQueueAsync();
            await AssertEmptyQueueAsync(queue);

            await queue.EnqueueAsync(new SimpleWorkItem { Data = "Hello" });

            // Act
            var workItem = await queue.DequeueAsync(TimeSpan.Zero);
            Assert.NotNull(workItem?.Value);
            Assert.Equal("Hello", workItem.Value.Data);
            Assert.Equal(1, workItem.Attempts);
            await workItem.AbandonAsync();

            workItem = await queue.DequeueAsync(TimeSpan.FromSeconds(5));
            Assert.NotNull(workItem?.Value);
            Assert.Equal("Hello", workItem.Value.Data);
            Assert.Equal(2, workItem.Attempts);
            await workItem.AbandonAsync();

            // Assert
            if (_assertStats)
            {
                var stats = await queue.GetQueueStatsAsync();
                _logger.LogInformation("Stats after abandon: Queued={Queued} Working={Working} Deadletter={Deadletter} Abandoned={Abandoned} Dequeued={Dequeued}",
                    stats.Queued, stats.Working, stats.Deadletter, stats.Abandoned, stats.Dequeued);

                Assert.Equal(1, stats.Deadletter);
                Assert.Equal(0, stats.Queued);
                Assert.Equal(0, stats.Working);
            }
        }
        finally
        {
            await CleanupQueueAsync(queue);
        }
    }

    public virtual async Task DequeueAsync_WithPoisonMessage_MovesToDeadletterAsync()
    {
        // Use retries > 0 to prove poison messages go through the normal abandon/retry
        // cycle before being dead-lettered, allowing transient serializer misconfigurations
        // to self-heal on redeploy.
        const int retries = 2;
        var faultSerializer = new FaultInjectingSerializer();
        var queue = GetQueue(retries: retries, retryDelay: TimeSpan.Zero, retryMultipliers: [1], serializer: faultSerializer);
        if (queue is null)
            return;

        try
        {
            await queue.DeleteQueueAsync();
            await AssertEmptyQueueAsync(queue);

            // Arrange: enqueue a valid message (serializer works normally)
            await queue.EnqueueAsync(new SimpleWorkItem { Data = "poison-test" });

            // Flip the flag so deserialization throws on every dequeue
            faultSerializer.ShouldFailOnDeserialize = true;

            // Act: dequeue enough times to exhaust retries (initial attempt + retries)
            for (int attempt = 0; attempt <= retries; attempt++)
            {
                var entry = await queue.DequeueAsync(TimeSpan.FromSeconds(5));
                Assert.Null(entry);

                var intermediateStats = await queue.GetQueueStatsAsync();
                _logger.LogInformation("Poison message attempt {Attempt}: Queued={Queued} Deadletter={Deadletter} Abandoned={Abandoned}",
                    attempt + 1, intermediateStats.Queued, intermediateStats.Deadletter, intermediateStats.Abandoned);
            }

            // Assert: message should be dead-lettered after exhausting retries
            var stats = await queue.GetQueueStatsAsync();
            _logger.LogInformation("Poison message final stats: Queued={Queued} Deadletter={Deadletter} Abandoned={Abandoned}",
                stats.Queued, stats.Deadletter, stats.Abandoned);
            Assert.Equal(1, stats.Deadletter);
            Assert.Equal(0, stats.Queued);
        }
        finally
        {
            await CleanupQueueAsync(queue);
        }
    }

    public virtual async Task EnqueueAsync_WithSerializationError_ThrowsAndLeavesQueueEmptyAsync()
    {
        var faultSerializer = new FaultInjectingSerializer();
        var queue = GetQueue(serializer: faultSerializer);
        if (queue is null)
            return;

        try
        {
            await queue.DeleteQueueAsync();
            await AssertEmptyQueueAsync(queue);

            // Arrange: enable serialization failure before enqueue
            faultSerializer.ShouldFailOnSerialize = true;

            // Act & Assert: enqueue should throw since the message can't be serialized
            await Assert.ThrowsAnyAsync<Exception>(() =>
                queue.EnqueueAsync(new SimpleWorkItem { Data = "should-fail" }));

            // Assert: queue should remain empty — no corrupt data was persisted
            var stats = await queue.GetQueueStatsAsync();
            _logger.LogInformation("Enqueue serialization error stats: Queued={Queued} Deadletter={Deadletter}",
                stats.Queued, stats.Deadletter);
            Assert.Equal(0, stats.Queued);
            Assert.Equal(0, stats.Deadletter);
        }
        finally
        {
            await CleanupQueueAsync(queue);
        }
    }

    public virtual async Task CanAutoCompleteWorkerAsync()
    {
        using var queue = GetQueue();
        if (queue == null)
            return;

        using var cancellationTokenSource = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            await queue.DeleteQueueAsync();
            await AssertEmptyQueueAsync(queue);

            var resetEvent = new AsyncManualResetEvent(false);
            await queue.StartWorkingAsync(w =>
            {
                Assert.NotNull(w.Value);
                Assert.Equal("Hello", w.Value.Data);
                return Task.CompletedTask;
            }, true, cancellationTokenSource.Token);

            using (queue.Completed.AddSyncHandler((s, e) => { resetEvent.Set(); }))
            {
                await queue.EnqueueAsync(new SimpleWorkItem { Data = "Hello" });

                Assert.Equal(1, (await queue.GetQueueStatsAsync()).Enqueued);
                await resetEvent.WaitAsync(TimeSpan.FromSeconds(2));

                if (_assertStats)
                {
                    var stats = await queue.GetQueueStatsAsync();
                    Assert.Equal(0, stats.Queued);
                    Assert.Equal(0, stats.Errors);
                    Assert.Equal(1, stats.Completed);
                }
            }
        }
        finally
        {
            await cancellationTokenSource.CancelAsync();
            await CleanupQueueAsync(queue);
        }
    }

    public virtual async Task CanHaveMultipleQueueInstancesAsync()
    {
        using var queue = GetQueue(retries: 0, retryDelay: TimeSpan.Zero);
        if (queue == null)
            return;

        using var cancellationTokenSource = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            await queue.DeleteQueueAsync();
            await AssertEmptyQueueAsync(queue);

            const int workItemCount = 500;
            const int workerCount = 3;
            var countdown = new AsyncCountdownEvent(workItemCount);
            var info = new WorkInfo();
            var workers = new List<IQueue<SimpleWorkItem>> { queue };

            try
            {
                for (int i = 0; i < workerCount; i++)
                {
                    var q = GetQueue(retries: 0, retryDelay: TimeSpan.Zero);
                    Assert.NotNull(q);

                    _logger.LogTrace("Queue Id: {QueueId}, I: {Instance}", q.QueueId, i);
                    await q.StartWorkingAsync(w => DoWorkAsync(w, countdown, info), cancellationToken: cancellationTokenSource.Token);
                    workers.Add(q);
                }

                await Parallel.ForEachAsync(Enumerable.Range(1, workItemCount), cancellationTokenSource.Token, async (i, _) =>
                {
                    string? id = await queue.EnqueueAsync(new SimpleWorkItem
                    {
                        Data = "Hello",
                        Id = i
                    });
                    _logger.LogTrace("Enqueued Index: {Instance} Id: {QueueEntryId}", i, id);
                });

                await countdown.WaitAsync(cancellationTokenSource.Token);
                await Task.Delay(50, cancellationTokenSource.Token);

                _logger.LogInformation("Work Info Stats: Completed: {Completed} Abandoned: {Abandoned} Error: {Errors}", info.CompletedCount, info.AbandonCount, info.ErrorCount);
                Assert.Equal(workItemCount, info.CompletedCount + info.AbandonCount + info.ErrorCount);

                // In memory queue doesn't share state.
                if (queue.GetType() == typeof(InMemoryQueue<SimpleWorkItem>))
                {
                    var stats = await queue.GetQueueStatsAsync();
                    Assert.Equal(0, stats.Working);
                    Assert.Equal(0, stats.Timeouts);
                    Assert.Equal(workItemCount, stats.Enqueued);
                    Assert.Equal(workItemCount, stats.Dequeued);
                    Assert.Equal(info.CompletedCount, stats.Completed);
                    Assert.Equal(info.ErrorCount, stats.Errors);
                    Assert.Equal(info.AbandonCount, stats.Abandoned - info.ErrorCount);
                    Assert.Equal(info.AbandonCount + stats.Errors, stats.Deadletter);
                }
                else if (_assertStats)
                {
                    var workerStats = new List<QueueStats>();
                    for (int i = 0; i < workers.Count; i++)
                    {
                        var stats = await workers[i].GetQueueStatsAsync();
                        _logger.LogInformation("Worker#{Id} Working: {Working} Completed: {Completed} Abandoned: {Abandoned} Error: {Errors} Deadletter: {Deadletter}", i, stats.Working, stats.Completed, stats.Abandoned, stats.Errors, stats.Deadletter);
                        workerStats.Add(stats);
                    }

                    Assert.Equal(info.CompletedCount, workerStats.Sum(s => s.Completed));
                    Assert.Equal(info.ErrorCount, workerStats.Sum(s => s.Errors));
                    Assert.Equal(info.AbandonCount, workerStats.Sum(s => s.Abandoned) - info.ErrorCount);
                    Assert.Equal(info.AbandonCount + workerStats.Sum(s => s.Errors), (workerStats.LastOrDefault()?.Deadletter ?? 0));
                    //Expected: 260
                    //Actual:   125
                }
            }
            finally
            {
                await cancellationTokenSource.CancelAsync();
                foreach (var q in workers)
                    await CleanupQueueAsync(q);
            }
        }
        finally
        {
            await CleanupQueueAsync(queue);
        }
    }

    public virtual async Task CanDelayRetryAsync()
    {
        using var queue = GetQueue(workItemTimeout: TimeSpan.FromSeconds(1), retryDelay: TimeSpan.FromSeconds(1));
        if (queue == null)
            return;

        try
        {
            await queue.DeleteQueueAsync();
            await AssertEmptyQueueAsync(queue);

            await queue.EnqueueAsync(new SimpleWorkItem
            {
                Data = "Hello"
            });

            var workItem = await queue.DequeueAsync(TimeSpan.Zero);
            Assert.NotNull(workItem?.Value);
            Assert.Equal("Hello", workItem.Value.Data);

            var startTime = DateTime.UtcNow;
            await workItem.AbandonAsync();
            Assert.Equal(1, (await queue.GetQueueStatsAsync()).Abandoned);

            workItem = await queue.DequeueAsync(TimeSpan.FromSeconds(5));
            var elapsed = DateTime.UtcNow.Subtract(startTime);
            _logger.LogTrace("Time {Elapsed}", elapsed);
            Assert.NotNull(workItem);
            Assert.InRange(elapsed, TimeSpan.FromMilliseconds(900), TimeSpan.FromSeconds(10));
            await workItem.CompleteAsync();

            if (_assertStats)
                Assert.Equal(0, (await queue.GetQueueStatsAsync()).Queued);
        }
        finally
        {
            await CleanupQueueAsync(queue);
        }
    }

    public virtual async Task CanRunWorkItemWithMetricsAsync()
    {
        int completedCount = 0;

        using var queue = new InMemoryQueue<WorkItemData>(o => o.LoggerFactory(Log).MetricsPollingInterval(TimeSpan.Zero));

        Task Handler(object sender, CompletedEventArgs<WorkItemData> e)
        {
            completedCount++;
            return Task.CompletedTask;
        }

        using var metrics = new InMemoryMetrics(FoundatioDiagnostics.Meter.Name, _logger);

        using (queue.Completed.AddHandler(Handler))
        {
            _logger.LogTrace("Before enqueue");
            await queue.EnqueueAsync(new SimpleWorkItem { Id = 1, Data = "Testing" });
            await queue.EnqueueAsync(new SimpleWorkItem { Id = 2, Data = "Testing" });
            await queue.EnqueueAsync(new SimpleWorkItem { Id = 3, Data = "Testing" });

            await Task.Delay(100, TestCancellationToken);

            _logger.LogTrace("Before dequeue");
            var item = await queue.DequeueAsync();
            Assert.NotNull(item);

            await Task.Delay(100, TestCancellationToken);
            await item.CompleteAsync();

            item = await queue.DequeueAsync();
            Assert.NotNull(item);

            await Task.Delay(100, TestCancellationToken);
            await item.CompleteAsync();

            item = await queue.DequeueAsync();
            Assert.NotNull(item);

            await Task.Delay(100, TestCancellationToken);
            await item.AbandonAsync();

            _logger.LogTrace("Before asserts");
            Assert.Equal(2, completedCount);

            metrics.RecordObservableInstruments();
            Assert.InRange(metrics.Max<long>("foundatio.workitemdata.count"), 1, 3);
            Assert.InRange(metrics.Max<long>("foundatio.workitemdata.working"), 0, 1);

            Assert.Equal(3, metrics.Sum<long>("foundatio.workitemdata.simple.enqueued"));
            Assert.Equal(3, metrics.Sum<long>("foundatio.workitemdata.enqueued"));

            Assert.Equal(3, metrics.Sum<long>("foundatio.workitemdata.simple.dequeued"));
            Assert.Equal(3, metrics.Sum<long>("foundatio.workitemdata.dequeued"));

            Assert.Equal(2, metrics.Sum<long>("foundatio.workitemdata.simple.completed"));
            Assert.Equal(2, metrics.Sum<long>("foundatio.workitemdata.completed"));

            Assert.Equal(1, metrics.Sum<long>("foundatio.workitemdata.simple.abandoned"));
            Assert.Equal(1, metrics.Sum<long>("foundatio.workitemdata.abandoned"));

            var measurements = metrics.GetMeasurements<double>("foundatio.workitemdata.simple.queuetime");
            Assert.Equal(3, measurements.Count);
            measurements = metrics.GetMeasurements<double>("foundatio.workitemdata.queuetime");
            Assert.Equal(3, measurements.Count);

            measurements = metrics.GetMeasurements<double>("foundatio.workitemdata.simple.processtime");
            Assert.Equal(3, measurements.Count);
            measurements = metrics.GetMeasurements<double>("foundatio.workitemdata.processtime");
            Assert.Equal(3, measurements.Count);
        }
    }

    public virtual async Task CanRenewLockAsync()
    {
        Log.SetLogLevel<InMemoryQueue<SimpleWorkItem>>(LogLevel.Trace);

        // Need large value to reproduce this test
        var workItemTimeout = TimeSpan.FromSeconds(1);
        // Slightly shorter than the timeout to ensure we haven't lost the lock
        var renewWait = TimeSpan.FromSeconds(workItemTimeout.TotalSeconds * .25d);

        using var queue = GetQueue(retryDelay: TimeSpan.Zero, workItemTimeout: workItemTimeout);
        if (queue == null)
            return;

        try
        {
            await queue.DeleteQueueAsync();
            await AssertEmptyQueueAsync(queue);

            await queue.EnqueueAsync(new SimpleWorkItem
            {
                Data = "Hello"
            });
            var entry = await queue.DequeueAsync(TimeSpan.Zero);
            Assert.NotNull(entry?.Value);
            Assert.Equal("Hello", entry.Value.Data);

            _logger.LogTrace("Waiting for {RenewWait:g} before renewing lock", renewWait);
            await Task.Delay(renewWait);
            _logger.LogTrace("Renewing lock");
            await entry.RenewLockAsync();
            _logger.LogTrace("Waiting for {RenewWait:g} to see if lock was renewed", renewWait);
            await Task.Delay(renewWait);

            // We shouldn't get another item here if RenewLock works.
            _logger.LogTrace("Attempting to dequeue item that shouldn't exist");
            var nullWorkItem = await queue.DequeueAsync(TimeSpan.Zero);
            Assert.Null(nullWorkItem);
            await entry.CompleteAsync();

            if (_assertStats)
                Assert.Equal(0, (await queue.GetQueueStatsAsync()).Queued);
        }
        finally
        {
            await CleanupQueueAsync(queue);
        }
    }

    public virtual async Task CanAbandonQueueEntryOnceAsync()
    {
        using var queue = GetQueue();
        if (queue == null)
            return;

        try
        {
            await queue.DeleteQueueAsync();
            await AssertEmptyQueueAsync(queue);

            await queue.EnqueueAsync(new SimpleWorkItem { Data = "Hello" });
            Assert.Equal(1, (await queue.GetQueueStatsAsync()).Enqueued);

            var workItem = await queue.DequeueAsync(TimeSpan.Zero);
            Assert.NotNull(workItem?.Value);
            Assert.Equal("Hello", workItem.Value.Data);
            Assert.Equal(1, (await queue.GetQueueStatsAsync()).Dequeued);

            await workItem.AbandonAsync();
            Assert.True(workItem.IsAbandoned);
            Assert.False(workItem.IsCompleted);
            await Assert.ThrowsAnyAsync<Exception>(() => workItem.AbandonAsync());
            await Assert.ThrowsAnyAsync<Exception>(() => workItem.CompleteAsync());
            await Assert.ThrowsAnyAsync<Exception>(() => workItem.CompleteAsync());

            if (_assertStats)
            {
                var stats = await queue.GetQueueStatsAsync();
                Assert.Equal(1, stats.Abandoned);
                Assert.Equal(0, stats.Completed);
                Assert.Equal(0, stats.Deadletter);
                Assert.Equal(1, stats.Dequeued);
                Assert.Equal(1, stats.Enqueued);
                Assert.Equal(0, stats.Errors);
                Assert.InRange(stats.Queued, 0, 1);
                Assert.Equal(0, stats.Timeouts);
                Assert.Equal(0, stats.Working);
            }

            if (workItem is QueueEntry<SimpleWorkItem> queueEntry)
                Assert.Equal(1, queueEntry.Attempts);

            await queue.EnqueueAsync(new SimpleWorkItem { Data = "Hello" });
            workItem = await queue.DequeueAsync(TimeSpan.Zero);

            Assert.NotNull(workItem);
            await queue.AbandonAsync(workItem);
            Assert.True(workItem.IsAbandoned);
            Assert.False(workItem.IsCompleted);
            await Assert.ThrowsAnyAsync<Exception>(() => workItem.CompleteAsync());
            await Assert.ThrowsAnyAsync<Exception>(() => workItem.AbandonAsync());
            await Assert.ThrowsAnyAsync<Exception>(() => queue.AbandonAsync(workItem));
            await Assert.ThrowsAnyAsync<Exception>(() => queue.CompleteAsync(workItem));
        }
        finally
        {
            await CleanupQueueAsync(queue);
        }
    }

    public virtual async Task CanCompleteQueueEntryOnceAsync()
    {
        using var queue = GetQueue();
        if (queue == null)
            return;

        try
        {
            await queue.DeleteQueueAsync();
            await queue.EnqueueAsync(new SimpleWorkItem { Data = "Hello" });

            Assert.Equal(1, (await queue.GetQueueStatsAsync()).Enqueued);

            var workItem = await queue.DequeueAsync(TimeSpan.Zero);
            Assert.NotNull(workItem?.Value);
            Assert.Equal("Hello", workItem.Value.Data);
            Assert.Equal(1, (await queue.GetQueueStatsAsync()).Dequeued);

            await workItem.CompleteAsync();
            await Assert.ThrowsAnyAsync<Exception>(() => workItem.CompleteAsync());
            await Assert.ThrowsAnyAsync<Exception>(() => workItem.AbandonAsync());
            await Assert.ThrowsAnyAsync<Exception>(() => workItem.AbandonAsync());

            if (_assertStats)
            {
                var stats = await queue.GetQueueStatsAsync();
                Assert.Equal(0, stats.Abandoned);
                Assert.Equal(1, stats.Completed);
                Assert.Equal(0, stats.Deadletter);
                Assert.Equal(1, stats.Dequeued);
                Assert.Equal(1, stats.Enqueued);
                Assert.Equal(0, stats.Errors);
                Assert.Equal(0, stats.Queued);
                Assert.Equal(0, stats.Timeouts);
                Assert.Equal(0, stats.Working);
            }

            if (workItem is QueueEntry<SimpleWorkItem> queueEntry)
                Assert.Equal(1, queueEntry.Attempts);
        }
        finally
        {
            await CleanupQueueAsync(queue);
        }
    }

    public virtual async Task CanDequeueWithLockingAsync()
    {
        using var cache = new InMemoryCacheClient(o => o.LoggerFactory(Log));
        using var messageBus = new InMemoryMessageBus(o => o.LoggerFactory(Log));

        var distributedLock = new CacheLockProvider(cache, messageBus, null, null, Log);
        await CanDequeueWithLockingImpAsync(distributedLock);
    }

    protected async Task CanDequeueWithLockingImpAsync(CacheLockProvider distributedLock)
    {
        using var queue = GetQueue(retryDelay: TimeSpan.Zero, retries: 0);
        if (queue == null)
            return;

        using var cancellationTokenSource = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            await queue.DeleteQueueAsync();
            await AssertEmptyQueueAsync(queue);

            var resetEvent = new AsyncAutoResetEvent();
            await queue.StartWorkingAsync(async w =>
            {
                _logger.LogInformation("Acquiring distributed lock in work item");
                var l = await distributedLock.AcquireAsync("test", cancellationToken: cancellationTokenSource.Token);
                _logger.LogInformation("Acquired distributed lock");
                await Task.Delay(TimeSpan.FromMilliseconds(250));
                await l.ReleaseAsync();
                _logger.LogInformation("Released distributed lock");

                await w.CompleteAsync();
                resetEvent.Set();
            }, cancellationToken: cancellationTokenSource.Token);

            await queue.EnqueueAsync(new SimpleWorkItem { Data = "Hello" });
            await resetEvent.WaitAsync(TimeSpan.FromSeconds(5));

            if (_assertStats)
            {
                await Task.Delay(1);
                var stats = await queue.GetQueueStatsAsync();
                _logger.LogInformation("Completed: {Completed} Errors: {Errors} Deadletter: {Deadletter} Working: {Working} ", stats.Completed, stats.Errors, stats.Deadletter, stats.Working);
                Assert.Equal(1, stats.Completed);
            }
        }
        finally
        {
            await cancellationTokenSource.CancelAsync();
            await CleanupQueueAsync(queue);
        }
    }

    public virtual async Task CanHaveMultipleQueueInstancesWithLockingAsync()
    {
        using var cache = new InMemoryCacheClient(o => o.LoggerFactory(Log));
        using var messageBus = new InMemoryMessageBus(o => o.LoggerFactory(Log));

        var distributedLock = new CacheLockProvider(cache, messageBus, null, null, Log);
        await CanHaveMultipleQueueInstancesWithLockingImplAsync(distributedLock);
    }

    protected async Task CanHaveMultipleQueueInstancesWithLockingImplAsync(CacheLockProvider distributedLock)
    {
        using var queue = GetQueue(retries: 0, retryDelay: TimeSpan.Zero);
        if (queue == null)
            return;

        using var cancellationTokenSource = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            await queue.DeleteQueueAsync();
            await AssertEmptyQueueAsync(queue);

            const int workItemCount = 16;
            const int workerCount = 4;
            var countdown = new AsyncCountdownEvent(workItemCount);
            var info = new WorkInfo();
            var workers = new List<IQueue<SimpleWorkItem>> { queue };

            try
            {
                for (int i = 0; i < workerCount; i++)
                {
                    var q = GetQueue(retries: 0, retryDelay: TimeSpan.Zero);
                    Assert.NotNull(q);
                    int instanceCount = i;
                    await q.StartWorkingAsync(async w =>
                    {
                        _logger.LogInformation("[{Instance}] Acquiring distributed lock in work item: {QueueEntryId}", instanceCount, w.Id);
                        var l = await distributedLock.AcquireAsync("test", cancellationToken: cancellationTokenSource.Token);
                        _logger.LogInformation("[{Instance}] Acquired distributed lock: {QueueEntryId}", instanceCount, w.Id);
                        await Task.Delay(TimeSpan.FromMilliseconds(50), cancellationTokenSource.Token);
                        await l.ReleaseAsync();
                        _logger.LogInformation("[{Instance}] Released distributed lock: {QueueEntryId}", instanceCount, w.Id);

                        await w.CompleteAsync();
                        info.IncrementCompletedCount();
                        countdown.Signal();
                        _logger.LogInformation("[{Instance}] Signaled countdown: {QueueEntryId}", instanceCount, w.Id);
                    }, cancellationToken: cancellationTokenSource.Token);
                    workers.Add(q);
                }

                await Parallel.ForEachAsync(Enumerable.Range(1, workItemCount), cancellationTokenSource.Token, async (i, _) =>
                {
                    string? id = await queue.EnqueueAsync(new SimpleWorkItem
                    {
                        Data = "Hello",
                        Id = i
                    });
                    _logger.LogTrace("Enqueued Index: {Instance} Id: {QueueEntryId}", i, id);
                });

                await countdown.WaitAsync(TimeSpan.FromSeconds(5));
                await Task.Delay(50, cancellationTokenSource.Token);
                _logger.LogTrace("Completed: {Completed} Abandoned: {Abandoned} Error: {Errors}", info.CompletedCount, info.AbandonCount, info.ErrorCount);

                _logger.LogInformation("Work Info Stats: Completed: {Completed} Abandoned: {Abandoned} Error: {Errors}", info.CompletedCount, info.AbandonCount, info.ErrorCount);
                Assert.Equal(workItemCount, info.CompletedCount + info.AbandonCount + info.ErrorCount);

                // In memory queue doesn't share state.
                if (queue.GetType() == typeof(InMemoryQueue<SimpleWorkItem>))
                {
                    var stats = await queue.GetQueueStatsAsync();
                    Assert.Equal(info.CompletedCount, stats.Completed);
                }
                else
                {
                    var workerStats = new List<QueueStats>();
                    for (int i = 0; i < workers.Count; i++)
                    {
                        var stats = await workers[i].GetQueueStatsAsync();
                        _logger.LogInformation("Worker#{Id} Working: {Working} Completed: {Completed} Abandoned: {Abandoned} Error: {Errors} Deadletter: {Deadletter}", i, stats.Working, stats.Completed, stats.Abandoned, stats.Errors, stats.Deadletter);
                        workerStats.Add(stats);
                    }

                    Assert.Equal(info.CompletedCount, workerStats.Sum(s => s.Completed));
                }
            }
            finally
            {
                await cancellationTokenSource.CancelAsync();
                foreach (var q in workers)
                    await CleanupQueueAsync(q);
            }
        }
        finally
        {
            await CleanupQueueAsync(queue);
        }
    }

    protected async Task DoWorkAsync(IQueueEntry<SimpleWorkItem> w, AsyncCountdownEvent countdown, WorkInfo info)
    {
        Assert.NotNull(w.Value);
        _logger.LogTrace("Starting: {Id}", w.Value.Id);
        Assert.Equal("Hello", w.Value.Data);

        try
        {
            // randomly complete, abandon or blowup.
            if (RandomData.GetBool())
            {
                _logger.LogTrace("Completing: {Id}", w.Value.Id);
                await w.CompleteAsync();
                info.IncrementCompletedCount();
            }
            else if (RandomData.GetBool())
            {
                _logger.LogTrace("Abandoning: {Id}", w.Value.Id);
                await w.AbandonAsync();
                info.IncrementAbandonCount();
            }
            else
            {
                _logger.LogTrace("Erroring: {Id}", w.Value.Id);
                info.IncrementErrorCount();
                throw new Exception();
            }
        }
        finally
        {
            _logger.LogTrace("Signal {CurrentCount}", countdown.CurrentCount);
            countdown.Signal();
        }
    }

    protected async Task AssertEmptyQueueAsync(IQueue<SimpleWorkItem> queue)
    {
        if (_assertStats)
        {
            var stats = await queue.GetQueueStatsAsync();
            Assert.Equal(0, stats.Abandoned);
            Assert.Equal(0, stats.Completed);
            Assert.Equal(0, stats.Deadletter);
            Assert.Equal(0, stats.Dequeued);
            Assert.Equal(0, stats.Enqueued);
            Assert.Equal(0, stats.Errors);
            Assert.Equal(0, stats.Queued);
            Assert.Equal(0, stats.Timeouts);
            Assert.Equal(0, stats.Working);
        }
    }

    public virtual async Task MaintainJobNotAbandon_NotWorkTimeOutEntry()
    {
        using var queue = GetQueue(retries: 0, workItemTimeout: TimeSpan.FromSeconds(1), retryDelay: TimeSpan.Zero);
        if (queue == null)
            return;
        try
        {
            await queue.DeleteQueueAsync();
            await AssertEmptyQueueAsync(queue);
            var enqueueTask1 = queue.EnqueueAsync(new SimpleWorkItem
            {
                Data = "Hello World",
                Id = 1
            });
            var enqueueTask2 = queue.EnqueueAsync(new SimpleWorkItem
            {
                Data = "Hello World",
                Id = 2
            });

            var dequeuedQueueItem = Assert.IsAssignableFrom<QueueEntry<SimpleWorkItem>>(await queue.DequeueAsync());
            Assert.NotNull(dequeuedQueueItem.Value);
            // The first dequeued item works for 900 milliseconds less than work timeout(1s).
            await Task.Delay(900);
            await dequeuedQueueItem.CompleteAsync();
            Assert.True(dequeuedQueueItem.IsCompleted);
            Assert.False(dequeuedQueueItem.IsAbandoned);

            dequeuedQueueItem = Assert.IsAssignableFrom<QueueEntry<SimpleWorkItem>>(await queue.DequeueAsync());
            Assert.NotNull(dequeuedQueueItem.Value);
            // The second dequeued item works for 900 milliseconds less than work timeout(1s).
            await Task.Delay(900);
            await dequeuedQueueItem.CompleteAsync();
            Assert.True(dequeuedQueueItem.IsCompleted);
            Assert.False(dequeuedQueueItem.IsAbandoned);

            if (_assertStats)
            {
                var stats = await queue.GetQueueStatsAsync();
                Assert.Equal(0, stats.Working);
                Assert.Equal(0, stats.Abandoned);
                Assert.Equal(2, stats.Completed);
            }

            await Task.WhenAll(enqueueTask1, enqueueTask2);
        }
        finally
        {
            await CleanupQueueAsync(queue);
        }
    }

    public virtual async Task CanHandleAutoAbandonInWorker()
    {
        // create queue with short work item timeout so it will be auto-abandoned
        using var queue = GetQueue(workItemTimeout: TimeSpan.FromSeconds(1));
        if (queue == null)
            return;

        using var cancellationTokenSource = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            await queue.DeleteQueueAsync();

            var successEvent = new AsyncAutoResetEvent();
            var errorEvent = new AsyncAutoResetEvent();

            await queue.StartWorkingAsync(async item =>
            {
                Assert.NotNull(item.Value);
                _logger.LogDebug("Processing item: {QueueEntryId} Value={Value}", item.Id, item.Value.Data);
                if (item.Value is { Data: "Delay" })
                {
                    // wait for queue item to get auto abandoned
                    var stats = await queue.GetQueueStatsAsync();
                    var sw = Stopwatch.StartNew();
                    do
                    {
                        if (stats.Abandoned > 0)
                        {
                            _logger.LogTrace("Breaking, queue item was abandoned");
                            break;
                        }

                        stats = await queue.GetQueueStatsAsync();
                        _logger.LogTrace("Getting updated stats... Queued={Queued}, Working={Working}, Abandoned={Abandoned} Deadletter={Deadletter}, Enqueued={Enqueued}, Dequeued={Dequeued}, Completed={Completed}, Errors={Errors}, Timeouts={Timeouts}",
                            stats.Queued, stats.Working, stats.Abandoned, stats.Deadletter, stats.Enqueued, stats.Dequeued, stats.Completed, stats.Errors, stats.Timeouts);

                        await Task.Delay(250, cancellationTokenSource.Token);
                    } while (sw.Elapsed < TimeSpan.FromSeconds(5));

                    Assert.Equal(1, stats.Abandoned);
                }

                try
                {
                    await item.CompleteAsync();
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Error completing item: {Message}", ex.Message);
                    errorEvent.Set();
                    throw;
                }

                successEvent.Set();
            }, cancellationToken: cancellationTokenSource.Token);

            await queue.EnqueueAsync(new SimpleWorkItem { Data = "Delay" });
            await queue.EnqueueAsync(new SimpleWorkItem { Data = "No Delay" });

            await errorEvent.WaitAsync(TimeSpan.FromSeconds(10));
            await successEvent.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            await cancellationTokenSource.CancelAsync();
            await CleanupQueueAsync(queue);
        }
    }

    public virtual Task AbandonAsync_WithGroupId_PreservesGroupIdOnRetryAsync()
    {
        return AssertAbandonPreservesGroupIdAsync(TimeSpan.Zero);
    }

    public virtual Task AbandonAsync_WithGroupIdAndRetryDelay_PreservesGroupIdOnRetryAsync()
    {
        return AssertAbandonPreservesGroupIdAsync(TimeSpan.FromSeconds(1));
    }

    private async Task AssertAbandonPreservesGroupIdAsync(TimeSpan retryDelay)
    {
        // Arrange
        using var queue = GetQueue(retryDelay: retryDelay);
        if (queue is null)
            return;

        try
        {
            await queue.DeleteQueueAsync();
            await AssertEmptyQueueAsync(queue);

            await queue.EnqueueAsync(new SimpleWorkItem { Data = "group-id-retry" },
                new QueueEntryOptions { GroupId = "tenant-123" });

            var workItem = await queue.DequeueAsync(TimeSpan.FromSeconds(5));
            Assert.NotNull(workItem);
            Assert.Equal("tenant-123", workItem.GroupId);

            // Act
            await workItem.AbandonAsync();
            workItem = await queue.DequeueAsync(TimeSpan.FromSeconds(10));

            // Assert
            Assert.NotNull(workItem);
            Assert.Equal(2, workItem.Attempts);
            Assert.Equal("tenant-123", workItem.GroupId);
            await workItem.CompleteAsync();
        }
        finally
        {
            await CleanupQueueAsync(queue);
        }
    }

    public virtual async Task DequeueAsync_WithDispose_AutoAbandonsEntryAsync()
    {
        // Arrange
        using var queue = GetQueue(retries: 1, retryDelay: TimeSpan.Zero);
        if (queue is null)
            return;

        try
        {
            await queue.DeleteQueueAsync();
            await AssertEmptyQueueAsync(queue);

            await queue.EnqueueAsync(new SimpleWorkItem { Data = "dispose-test" });

            // Act
            var workItem = await queue.DequeueAsync(TimeSpan.Zero);
            Assert.NotNull(workItem);
            Assert.NotNull(workItem.Value);
            Assert.Equal("dispose-test", workItem.Value.Data);
            await workItem.DisposeAsync();

            // Assert
            await Task.Delay(100, TestCancellationToken);
            if (_assertStats)
            {
                var stats = await queue.GetQueueStatsAsync();
                Assert.True(stats.Abandoned > 0 || stats.Queued > 0,
                    $"Expected item to be abandoned or re-queued after dispose. Stats: Abandoned={stats.Abandoned}, Queued={stats.Queued}");
            }
        }
        finally
        {
            await CleanupQueueAsync(queue);
        }
    }

    public virtual async Task EnqueueAsync_WhenEnqueuingHandlerClearsGroupId_EnqueuesWithoutGroupAsync()
    {
        // Arrange
        using var queue = GetQueue();
        if (queue is null)
            return;

        try
        {
            await queue.DeleteQueueAsync();
            await AssertEmptyQueueAsync(queue);
            queue.Enqueuing.AddHandler((_, args) =>
            {
                args.Options.GroupId = String.Empty;
                return Task.CompletedTask;
            });

            // Act
            await queue.EnqueueAsync(new SimpleWorkItem { Data = "cleared-group-id" }, new QueueEntryOptions { GroupId = "tenant-123" });

            // Assert
            var workItem = await queue.DequeueAsync(TimeSpan.FromSeconds(5));
            Assert.NotNull(workItem);
            Assert.Equal("cleared-group-id", workItem.Value.Data);
            Assert.Null(workItem.GroupId);
            await workItem.CompleteAsync();
        }
        finally
        {
            await CleanupQueueAsync(queue);
        }
    }

    public virtual async Task EnqueueAsync_WithEmptyGroupId_EnqueuesWithoutGroupAsync()
    {
        // Arrange
        using var queue = GetQueue();
        if (queue is null)
            return;

        try
        {
            await queue.DeleteQueueAsync();
            await AssertEmptyQueueAsync(queue);

            // Act
            await queue.EnqueueAsync(new SimpleWorkItem { Data = "empty-group-id" }, new QueueEntryOptions { GroupId = String.Empty });

            // Assert
            var workItem = await queue.DequeueAsync(TimeSpan.FromSeconds(5));
            Assert.NotNull(workItem);
            Assert.Equal("empty-group-id", workItem.Value.Data);
            Assert.Null(workItem.GroupId);
            await workItem.CompleteAsync();
        }
        finally
        {
            await CleanupQueueAsync(queue);
        }
    }

    public virtual async Task EnqueueAsync_WithGroupId_RoundTripsGroupIdAsync()
    {
        // Arrange
        using var queue = GetQueue();
        if (queue is null)
            return;

        try
        {
            await queue.DeleteQueueAsync();
            await AssertEmptyQueueAsync(queue);
            string? enqueuedGroupId = null;
            queue.Enqueued.AddHandler((_, args) =>
            {
                enqueuedGroupId = args.Entry.GroupId;
                return Task.CompletedTask;
            });

            // Act
            await queue.EnqueueAsync(new SimpleWorkItem { Data = "group-id-test" },
                new QueueEntryOptions { GroupId = "tenant-123" });

            // Assert
            Assert.Equal("tenant-123", enqueuedGroupId);
            var workItem = await queue.DequeueAsync(TimeSpan.FromSeconds(5));
            Assert.NotNull(workItem);
            Assert.Equal("group-id-test", workItem.Value.Data);
            Assert.Equal("tenant-123", workItem.GroupId);
            await workItem.CompleteAsync();
        }
        finally
        {
            await CleanupQueueAsync(queue);
        }
    }

    public virtual async Task EnqueueAsync_WithReusedOptions_DoesNotChangeCallerOptionsAsync()
    {
        // Arrange
        using var queue = GetQueue();
        if (queue is null)
            return;

        try
        {
            await queue.DeleteQueueAsync();
            await AssertEmptyQueueAsync(queue);
            var options = new QueueEntryOptions { GroupId = "tenant-123" };

            // Act
            for (int i = 0; i < 2; i++)
            {
                using var activity = new Activity("enqueue-" + i).Start();
                activity.TraceStateString = "vendor=value" + i;
                await queue.EnqueueAsync(new SimpleWorkItem { Data = "reused-options-" + i }, options);
            }

            // Assert
            Assert.Equal("tenant-123", options.GroupId);
            Assert.Null(options.CorrelationId);
            Assert.Empty(options.Properties);
            var dequeuedData = new List<string?>();
            for (int i = 0; i < 2; i++)
            {
                var workItem = await queue.DequeueAsync(TimeSpan.FromSeconds(5));
                Assert.NotNull(workItem);
                dequeuedData.Add(workItem.Value.Data);
                await workItem.CompleteAsync();
            }

            Assert.Equal(["reused-options-0", "reused-options-1"], dequeuedData.Order());
        }
        finally
        {
            await CleanupQueueAsync(queue);
        }
    }

    public virtual Task EnqueueAsync_WhenResolverReturnsNull_EnqueuesWithoutGroupAsync()
    {
        return AssertResolverWithoutGroupEnqueuesWithoutGroupAsync(null);
    }

    public virtual Task EnqueueAsync_WhenResolverReturnsEmpty_EnqueuesWithoutGroupAsync()
    {
        return AssertResolverWithoutGroupEnqueuesWithoutGroupAsync(String.Empty);
    }

    private async Task AssertResolverWithoutGroupEnqueuesWithoutGroupAsync(string? resolvedGroupId)
    {
        // Arrange
        using var queue = GetQueue(groupIdResolver: _ => resolvedGroupId);
        if (queue is null)
            return;

        try
        {
            await queue.DeleteQueueAsync();
            await AssertEmptyQueueAsync(queue);

            // Act
            await queue.EnqueueAsync(new SimpleWorkItem { Data = "no-group" });

            // Assert
            var workItem = await queue.DequeueAsync(TimeSpan.FromSeconds(5));
            Assert.NotNull(workItem);
            Assert.Null(workItem.GroupId);
            await workItem.CompleteAsync();
        }
        finally
        {
            await CleanupQueueAsync(queue);
        }
    }

    public virtual async Task EnqueueAsync_WithActivity_AppliesCorrelationBeforeEnqueuingHandlersAsync()
    {
        // Arrange
        using var queue = GetQueue(groupIdResolver: w => w.Data);
        if (queue is null)
            return;

        try
        {
            await queue.DeleteQueueAsync();
            await AssertEmptyQueueAsync(queue);
            string? handlerCorrelationId = null;
            string? handlerTraceParent = null;
            string? handlerTraceState = null;
            queue.Enqueuing.AddHandler((_, args) =>
            {
                handlerCorrelationId = args.Options.CorrelationId;
                handlerTraceParent = args.Options.Properties.TryGetValue("traceparent", out string? traceParent) ? traceParent : null;
                handlerTraceState = args.Options.Properties.TryGetValue("tracestate", out string? traceState) ? traceState : null;
                return Task.CompletedTask;
            });

            // Act
            ActivityTraceId traceId;
            using (var activity = new Activity("enqueue-test").Start())
            {
                activity.TraceStateString = "vendor=value";
                traceId = activity.TraceId;
                await queue.EnqueueAsync(new SimpleWorkItem { Data = "tenant-1" });
            }

            // Assert
            // The correlation id is the enqueue span when a listener samples it, otherwise the ambient activity.
            AssertTraceParent(handlerTraceParent, traceId);
            Assert.Equal(handlerTraceParent, handlerCorrelationId);
            Assert.Equal("vendor=value", handlerTraceState);
            var workItem = await queue.DequeueAsync(TimeSpan.FromSeconds(5));
            Assert.NotNull(workItem);
            await workItem.CompleteAsync();
        }
        finally
        {
            await CleanupQueueAsync(queue);
        }
    }

    public virtual async Task EnqueueAsync_WithEmptyGroupIdAndResolver_UsesPayloadValueAsync()
    {
        // Arrange
        using var queue = GetQueue(groupIdResolver: w => w.Data);
        if (queue is null)
            return;

        try
        {
            await queue.DeleteQueueAsync();
            await AssertEmptyQueueAsync(queue);
            var options = new QueueEntryOptions { GroupId = String.Empty };

            // Act
            await queue.EnqueueAsync(new SimpleWorkItem { Data = "tenant-1" }, options);

            // Assert
            Assert.Null(options.GroupId);
            var workItem = await queue.DequeueAsync(TimeSpan.FromSeconds(5));
            Assert.NotNull(workItem);
            Assert.Equal("tenant-1", workItem.GroupId);
            await workItem.CompleteAsync();
        }
        finally
        {
            await CleanupQueueAsync(queue);
        }
    }

    public virtual async Task EnqueueAsync_WithExplicitGroupId_OverridesResolverAsync()
    {
        // Arrange
        using var queue = GetQueue(groupIdResolver: w => w.Data);
        if (queue is null)
            return;

        try
        {
            await queue.DeleteQueueAsync();
            await AssertEmptyQueueAsync(queue);

            // Act
            await queue.EnqueueAsync(new SimpleWorkItem { Data = "tenant-1" }, new QueueEntryOptions { GroupId = "explicit" });

            // Assert
            var workItem = await queue.DequeueAsync(TimeSpan.FromSeconds(5));
            Assert.NotNull(workItem);
            Assert.Equal("explicit", workItem.GroupId);
            await workItem.CompleteAsync();
        }
        finally
        {
            await CleanupQueueAsync(queue);
        }
    }

    public virtual async Task EnqueueAsync_WithGroupIdResolver_DoesNotChangeCallerOptionsAsync()
    {
        // Arrange
        using var queue = GetQueue(groupIdResolver: w => w.Data);
        if (queue is null)
            return;

        try
        {
            await queue.DeleteQueueAsync();
            await AssertEmptyQueueAsync(queue);
            var options = new QueueEntryOptions();

            // Act
            using (var activity = new Activity("enqueue-test").Start())
            {
                activity.TraceStateString = "vendor=value";
                await queue.EnqueueAsync(new SimpleWorkItem { Data = "tenant-1" }, options);
            }

            // Assert
            Assert.Null(options.GroupId);
            Assert.Null(options.CorrelationId);
            Assert.Empty(options.Properties);
            var workItem = await queue.DequeueAsync(TimeSpan.FromSeconds(5));
            Assert.NotNull(workItem);
            await workItem.CompleteAsync();
        }
        finally
        {
            await CleanupQueueAsync(queue);
        }
    }

    public virtual async Task EnqueueAsync_WithGroupIdResolver_UsesPayloadValueAsync()
    {
        // Arrange
        using var queue = GetQueue(groupIdResolver: w => w.Data);
        if (queue is null)
            return;

        try
        {
            await queue.DeleteQueueAsync();
            await AssertEmptyQueueAsync(queue);

            // Act
            await queue.EnqueueAsync(new SimpleWorkItem { Data = "tenant-1" });

            // Assert
            var workItem = await queue.DequeueAsync(TimeSpan.FromSeconds(5));
            Assert.NotNull(workItem);
            Assert.Equal("tenant-1", workItem.GroupId);
            await workItem.CompleteAsync();
        }
        finally
        {
            await CleanupQueueAsync(queue);
        }
    }

    public virtual async Task EnqueueAsync_WithReusedOptionsAndGroupIdResolver_EnqueuesEachMessageAsync()
    {
        // Arrange
        using var queue = GetQueue(groupIdResolver: w => w.Data);
        if (queue is null)
            return;

        try
        {
            await queue.DeleteQueueAsync();
            await AssertEmptyQueueAsync(queue);
            var options = new QueueEntryOptions();

            // Act
            await queue.EnqueueAsync(new SimpleWorkItem { Data = "tenant-1" }, options);
            await queue.EnqueueAsync(new SimpleWorkItem { Data = "tenant-2" }, options);

            // Assert
            var groupIds = new List<string?>();
            for (int i = 0; i < 2; i++)
            {
                var workItem = await queue.DequeueAsync(TimeSpan.FromSeconds(5));
                Assert.NotNull(workItem);
                Assert.Equal(workItem.Value.Data, workItem.GroupId);
                groupIds.Add(workItem.GroupId);
                await workItem.CompleteAsync();
            }

            Assert.Equal(["tenant-1", "tenant-2"], groupIds.Order());
        }
        finally
        {
            await CleanupQueueAsync(queue);
        }
    }

    public virtual async Task EnqueueAsync_WithUniqueId_UsesProvidedIdAsync()
    {
        // Arrange
        using var queue = GetQueue();
        if (queue is null)
            return;

        try
        {
            await queue.DeleteQueueAsync();
            await AssertEmptyQueueAsync(queue);

            // Act
            string? entryId = await queue.EnqueueAsync(new SimpleWorkItem { Data = "unique-id-test" },
                new QueueEntryOptions { UniqueId = "my-custom-id-123" });

            // Assert
            Assert.NotNull(entryId);
            Assert.Equal("my-custom-id-123", entryId);
            var workItem = await queue.DequeueAsync(TimeSpan.Zero);
            Assert.NotNull(workItem);
            Assert.Equal("my-custom-id-123", workItem.Id);
            await workItem.CompleteAsync();
        }
        finally
        {
            await CleanupQueueAsync(queue);
        }
    }

    public virtual async Task EnqueueAsync_WithUniqueId_TagsSingleMessageIdAsync()
    {
        // Arrange
        using var queue = GetQueue();
        if (queue is null)
            return;

        try
        {
            await queue.DeleteQueueAsync();
            using var collector = new ActivityCollector();
            using var producer = collector.ProducerSource.StartActivity("Producer");
            Assert.NotNull(producer);

            // Act
            string? entryId = await queue.EnqueueAsync(new SimpleWorkItem { Data = "Hello" }, new QueueEntryOptions { UniqueId = "unique-1" });

            // Assert
            Assert.NotNull(entryId);
            var enqueue = await collector.WaitForStoppedAsync(a => a.OperationName == "Enqueue" && a.TraceId == producer.TraceId);
            var messageId = Assert.Single(enqueue.TagObjects, t => t.Key == "messaging.message.id");
            Assert.Equal(entryId, messageId.Value);
        }
        finally
        {
            await CleanupQueueAsync(queue);
        }
    }

    public virtual async Task GetDeadletterItemsAsync_WithDeadletteredEntry_ReturnsItemsAsync()
    {
        // Arrange
        using var queue = GetQueue(retries: 0, retryDelay: TimeSpan.Zero);
        if (queue is null)
            return;

        try
        {
            await queue.DeleteQueueAsync();
            await AssertEmptyQueueAsync(queue);

            await queue.EnqueueAsync(new SimpleWorkItem { Data = "deadletter-test" });
            var workItem = await queue.DequeueAsync(TimeSpan.Zero);
            Assert.NotNull(workItem);
            await workItem.AbandonAsync();

            if (_assertStats)
            {
                var stats = await queue.GetQueueStatsAsync();
                Assert.Equal(1, stats.Deadletter);
            }

            // Act
            var deadletterItems = await queue.GetDeadletterItemsAsync();

            // Assert
            var items = new List<SimpleWorkItem>(deadletterItems);
            Assert.Single(items);
            Assert.Equal("deadletter-test", items[0].Data);
        }
        finally
        {
            await CleanupQueueAsync(queue);
        }
    }

    public virtual async Task GetQueueActivity_AfterEnqueueAndDequeue_ReturnsTimestampsAsync()
    {
        // Arrange
        using var queue = GetQueue();
        if (queue is null)
            return;

        if (queue is not IQueueActivity activity)
            return;

        try
        {
            await queue.DeleteQueueAsync();
            Assert.Null(activity.LastEnqueueActivity);
            Assert.Null(activity.LastDequeueActivity);

            // Act
            await queue.EnqueueAsync(new SimpleWorkItem { Data = "activity-test" });

            // Assert
            Assert.NotNull(activity.LastEnqueueActivity);
            var enqueueTime = activity.LastEnqueueActivity.Value;
            Assert.True(enqueueTime <= DateTimeOffset.UtcNow);

            // Act
            var workItem = await queue.DequeueAsync(TimeSpan.Zero);
            Assert.NotNull(workItem);

            // Assert
            Assert.NotNull(activity.LastDequeueActivity);
            Assert.True(activity.LastDequeueActivity.Value >= enqueueTime);

            await workItem.CompleteAsync();
        }
        finally
        {
            await CleanupQueueAsync(queue);
        }
    }

    public virtual async Task GetQueueEntryMetadata_AfterDequeue_ReturnsValidTimestampsAsync()
    {
        // Arrange
        using var queue = GetQueue();
        if (queue is null)
            return;

        try
        {
            await queue.DeleteQueueAsync();
            await AssertEmptyQueueAsync(queue);

            var beforeEnqueue = DateTime.UtcNow;
            await queue.EnqueueAsync(new SimpleWorkItem { Data = "metadata-test" });

            // Act
            var workItem = await queue.DequeueAsync(TimeSpan.Zero);
            Assert.NotNull(workItem);

            // Assert
            if (workItem is IQueueEntryMetadata metadata)
            {
                Assert.True(metadata.EnqueuedTimeUtc >= beforeEnqueue.AddSeconds(-1),
                    $"EnqueuedTimeUtc {metadata.EnqueuedTimeUtc} should be >= {beforeEnqueue.AddSeconds(-1)}");
                Assert.True(metadata.DequeuedTimeUtc >= metadata.EnqueuedTimeUtc,
                    $"DequeuedTimeUtc {metadata.DequeuedTimeUtc} should be >= EnqueuedTimeUtc {metadata.EnqueuedTimeUtc}");
                Assert.True(metadata.ProcessingTime >= TimeSpan.Zero);
                Assert.True(metadata.TotalTime >= TimeSpan.Zero);
            }

            await workItem.CompleteAsync();
        }
        finally
        {
            await CleanupQueueAsync(queue);
        }
    }

    public virtual async Task QueueEntry_EntryType_ReturnsCorrectTypeAsync()
    {
        // Arrange
        using var queue = GetQueue();
        if (queue is null)
            return;

        try
        {
            await queue.DeleteQueueAsync();
            await AssertEmptyQueueAsync(queue);

            await queue.EnqueueAsync(new SimpleWorkItem { Data = "entrytype-test" });

            // Act
            var workItem = await queue.DequeueAsync(TimeSpan.Zero);
            Assert.NotNull(workItem);

            // Assert
            Assert.Equal(typeof(SimpleWorkItem), ((IQueueEntry)workItem).EntryType);

            await workItem.CompleteAsync();
        }
        finally
        {
            await CleanupQueueAsync(queue);
        }
    }

    public virtual async Task QueueEntry_GetValue_ReturnsUntypedValueAsync()
    {
        // Arrange
        using var queue = GetQueue();
        if (queue is null)
            return;

        try
        {
            await queue.DeleteQueueAsync();
            await AssertEmptyQueueAsync(queue);

            await queue.EnqueueAsync(new SimpleWorkItem { Data = "getvalue-test" });

            // Act
            var workItem = await queue.DequeueAsync(TimeSpan.Zero);
            Assert.NotNull(workItem);
            object untypedValue = ((IQueueEntry)workItem).GetValue();

            // Assert
            Assert.NotNull(untypedValue);
            Assert.IsType<SimpleWorkItem>(untypedValue);
            Assert.Equal("getvalue-test", ((SimpleWorkItem)untypedValue).Data);

            await workItem.CompleteAsync();
        }
        finally
        {
            await CleanupQueueAsync(queue);
        }
    }

    public virtual async Task Dispose_WithMaintenanceRunning_DoesNotThrowObjectDisposedException()
    {
        // Arrange
        var queue = GetQueue(runQueueMaintenance: true);
        if (queue is null)
            return;

        try
        {
            await queue.DeleteQueueAsync();
            await AssertEmptyQueueAsync(queue);

            await queue.EnqueueAsync(new SimpleWorkItem { Data = "trigger-maintenance" });
            var item = await queue.DequeueAsync(TimeSpan.FromSeconds(5));
            Assert.NotNull(item);
            await item.CompleteAsync();
            await Task.Delay(100);

            // Act
            var exception = Record.Exception(() => queue.Dispose());

            // Assert
            Assert.Null(exception);
        }
        finally
        {
            await CleanupQueueAsync(queue);
        }
    }

    public virtual async Task AbandonAsync_WithTraceContext_RetryKeepsTraceContextAsync()
    {
        // Arrange
        using var queue = GetQueue(retryDelay: TimeSpan.Zero);
        if (queue == null)
            return;

        try
        {
            await queue.DeleteQueueAsync();
            using var collector = new ActivityCollector();
            using var producer = collector.ProducerSource.StartActivity("Producer");
            Assert.NotNull(producer);

            await queue.EnqueueAsync(new SimpleWorkItem { Data = "Hello" });

            var entry = await queue.DequeueAsync(TimeSpan.FromSeconds(5));
            Assert.NotNull(entry);

            // Act
            await entry.AbandonAsync();

            // Assert
            entry = await queue.DequeueAsync(TimeSpan.FromSeconds(10));
            Assert.NotNull(entry);
            Assert.Equal(2, entry.Attempts);
            AssertTraceParent(FindProperty(entry.Properties, "traceparent"), producer.TraceId);
            Assert.Equal(FindProperty(entry.Properties, "traceparent"), entry.CorrelationId);
            await entry.CompleteAsync();
        }
        finally
        {
            await CleanupQueueAsync(queue);
        }
    }

    public virtual async Task DequeueAsync_WithTraceContext_RoundTripsTraceKeysAsync()
    {
        // Arrange
        using var queue = GetQueue();
        if (queue == null)
            return;

        try
        {
            await queue.DeleteQueueAsync();
            using var collector = new ActivityCollector();
            using var producer = collector.ProducerSource.StartActivity("Producer");
            Assert.NotNull(producer);
            producer.TraceStateString = "vendor=value";
            producer.AddBaggage("key1", "value1");

            await queue.EnqueueAsync(new SimpleWorkItem { Data = "Hello" });

            // Act
            var entry = await queue.DequeueAsync(TimeSpan.FromSeconds(5));

            // Assert
            Assert.NotNull(entry);
            AssertTraceParent(FindProperty(entry.Properties, "traceparent"), producer.TraceId);
            Assert.Equal("vendor=value", FindProperty(entry.Properties, "tracestate"));
            string? baggage = FindProperty(entry.Properties, "baggage");
            Assert.NotNull(baggage);
            Assert.Contains("key1", baggage);
            Assert.Contains("value1", baggage);
            await entry.CompleteAsync();
        }
        finally
        {
            await CleanupQueueAsync(queue);
        }
    }

    public virtual async Task EnqueueAsync_WithListener_CreatesProducerActivityAsync()
    {
        // Arrange
        using var queue = GetQueue();
        if (queue == null)
            return;

        try
        {
            await queue.DeleteQueueAsync();
            using var collector = new ActivityCollector();
            using var producer = collector.ProducerSource.StartActivity("Producer");
            Assert.NotNull(producer);

            // Act
            string? id = await queue.EnqueueAsync(new SimpleWorkItem { Data = "Hello" });

            // Assert
            Assert.NotNull(id);
            var enqueue = await collector.WaitForStoppedAsync(a => a.OperationName == "Enqueue" && a.TraceId == producer.TraceId);
            Assert.Equal(ActivityKind.Producer, enqueue.Kind);
            Assert.Equal(producer.SpanId, enqueue.ParentSpanId);
            Assert.Equal("send", enqueue.GetTagItem("messaging.operation.type"));
            Assert.Equal("enqueue", enqueue.GetTagItem("messaging.operation.name"));
            Assert.Equal(ExpectedMessagingSystem, enqueue.GetTagItem("messaging.system.name"));
            Assert.NotNull(enqueue.GetTagItem("messaging.destination.name"));
            Assert.Equal(id, enqueue.GetTagItem("messaging.message.id"));

            var entry = await queue.DequeueAsync(TimeSpan.FromSeconds(5));
            Assert.NotNull(entry);
            var context = AssertTraceParent(FindProperty(entry.Properties, "traceparent"), producer.TraceId);
            Assert.Equal(enqueue.SpanId, context.SpanId);
            await entry.CompleteAsync();
        }
        finally
        {
            await CleanupQueueAsync(queue);
        }
    }

    public virtual async Task EnqueueAsync_WithActiveActivity_SetsCorrelationIdToTraceParentAsync()
    {
        // Arrange
        using var queue = GetQueue();
        if (queue == null)
            return;

        try
        {
            await queue.DeleteQueueAsync();
            using var collector = new ActivityCollector();
            using var producer = collector.ProducerSource.StartActivity("Producer");
            Assert.NotNull(producer);

            // Act
            await queue.EnqueueAsync(new SimpleWorkItem { Data = "Hello" });

            // Assert
            var entry = await queue.DequeueAsync(TimeSpan.FromSeconds(5));
            Assert.NotNull(entry);
            string? traceParent = FindProperty(entry.Properties, "traceparent");
            Assert.NotNull(traceParent);
            Assert.Equal(traceParent, entry.CorrelationId);
            Assert.True(ActivityContext.TryParse(traceParent, null, out var parent));

            // A 13.0.x consumer does not read traceparent, it passes the correlation id as the parent id.
            using var consumer = collector.ProducerSource.StartActivity("ProcessQueueEntry", ActivityKind.Internal, parentId: entry.CorrelationId);
            Assert.NotNull(consumer);
            Assert.Equal(producer.TraceId, consumer.TraceId);
            Assert.Equal(parent.SpanId, consumer.ParentSpanId);
            await entry.CompleteAsync();
        }
        finally
        {
            await CleanupQueueAsync(queue);
        }
    }

    public virtual async Task EnqueueAsync_WithActiveActivity_WritesTraceParentPropertyAsync()
    {
        // Arrange
        using var queue = GetQueue();
        if (queue == null)
            return;

        try
        {
            await queue.DeleteQueueAsync();
            using var collector = new ActivityCollector();
            using var producer = collector.ProducerSource.StartActivity("Producer");
            Assert.NotNull(producer);

            // Act
            await queue.EnqueueAsync(new SimpleWorkItem { Data = "Hello" });

            // Assert
            var entry = await queue.DequeueAsync(TimeSpan.FromSeconds(5));
            Assert.NotNull(entry);
            AssertTraceParent(FindProperty(entry.Properties, "traceparent"), producer.TraceId);
            await entry.CompleteAsync();
        }
        finally
        {
            await CleanupQueueAsync(queue);
        }
    }

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();

        using var queue = GetQueue();
        if (queue is null)
            return;

        await queue.DeleteQueueAsync();
        GC.SuppressFinalize(this);
    }

    protected static ActivityContext AssertTraceParent(string? traceParent, ActivityTraceId expectedTraceId)
    {
        Assert.True(ActivityContext.TryParse(traceParent, null, out var context), $"Invalid traceparent: {traceParent}");
        Assert.Equal(expectedTraceId, context.TraceId);
        return context;
    }

    protected static string? FindProperty(IDictionary<string, string> properties, string key)
    {
        return properties.FirstOrDefault(p => String.Equals(p.Key, key, StringComparison.OrdinalIgnoreCase)).Value;
    }
}

public class WorkInfo
{
    private int _abandonCount;
    private int _errorCount;
    private int _completedCount;

    public int AbandonCount => _abandonCount;
    public int ErrorCount => _errorCount;
    public int CompletedCount => _completedCount;

    public void IncrementAbandonCount()
    {
        Interlocked.Increment(ref _abandonCount);
    }

    public void IncrementErrorCount()
    {
        Interlocked.Increment(ref _errorCount);
    }

    public void IncrementCompletedCount()
    {
        Interlocked.Increment(ref _completedCount);
    }
}
