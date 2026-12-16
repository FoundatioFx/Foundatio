# Queues

Queues offer First In, First Out (FIFO) message delivery with reliable processing semantics. Foundatio provides multiple queue implementations through the `IQueue<T>` interface.

## The IQueue Interface

[View source](https://github.com/FoundatioFx/Foundatio/blob/main/src/Foundatio/Queues/IQueue.cs)

```csharp
public interface IQueue<T> : IQueue where T : class
{
    AsyncEvent<EnqueuingEventArgs<T>> Enqueuing { get; }
    AsyncEvent<EnqueuedEventArgs<T>> Enqueued { get; }
    AsyncEvent<DequeuedEventArgs<T>> Dequeued { get; }
    AsyncEvent<LockRenewedEventArgs<T>> LockRenewed { get; }
    AsyncEvent<CompletedEventArgs<T>> Completed { get; }
    AsyncEvent<AbandonedEventArgs<T>> Abandoned { get; }
    AsyncEvent<QueueDeletedEventArgs<T>> QueueDeleted { get; }

    void AttachBehavior(IQueueBehavior<T> behavior);
    Task<string?> EnqueueAsync(T data, QueueEntryOptions? options = null);
    Task<IQueueEntry<T>?> DequeueAsync(CancellationToken cancellationToken);
    Task<IQueueEntry<T>?> DequeueAsync(TimeSpan? timeout = null);
    Task RenewLockAsync(IQueueEntry<T> queueEntry);
    Task CompleteAsync(IQueueEntry<T> queueEntry);
    Task AbandonAsync(IQueueEntry<T> queueEntry);
    Task<IEnumerable<T>> GetDeadletterItemsAsync(CancellationToken cancellationToken = default);
    Task StartWorkingAsync(Func<IQueueEntry<T>, CancellationToken, Task> handler,
                           bool autoComplete = false,
                           CancellationToken cancellationToken = default);
}

public interface IQueue : IHaveSerializer, IDisposable
{
    Task<QueueStats> GetQueueStatsAsync();
    Task DeleteQueueAsync();
    string QueueId { get; }
}
```

## Implementations

### InMemoryQueue

An in-memory queue implementation for development and testing:

[View source](https://github.com/FoundatioFx/Foundatio/blob/main/src/Foundatio/Queues/InMemoryQueue.cs)

```csharp
using Foundatio.Queues;

var queue = new InMemoryQueue<WorkItem>();

// Enqueue work
await queue.EnqueueAsync(new WorkItem { Id = 1, Data = "Hello" });

// Dequeue and process
var entry = await queue.DequeueAsync();
if (entry != null)
{
    Console.WriteLine($"Processing: {entry.Value.Data}");
    await entry.CompleteAsync();
}
```

### RedisQueue

Distributed queue using Redis (separate package):

[View source](https://github.com/FoundatioFx/Foundatio.Redis/blob/main/src/Foundatio.Redis/Queues/RedisQueue.cs)

```csharp
// dotnet add package Foundatio.Redis

using Foundatio.Redis.Queues;

var queue = new RedisQueue<WorkItem>(o => {
    o.ConnectionMultiplexer = redis;
    o.Name = "work-items";
    o.WorkItemTimeout = TimeSpan.FromMinutes(5);
});
```

### AzureServiceBusQueue

Queue using Azure Service Bus (separate package):

[View source](https://github.com/FoundatioFx/Foundatio.AzureServiceBus/blob/main/src/Foundatio.AzureServiceBus/Queues/AzureServiceBusQueue.cs)

```csharp
// dotnet add package Foundatio.AzureServiceBus

using Foundatio.AzureServiceBus.Queues;

var queue = new AzureServiceBusQueue<WorkItem>(o => {
    o.ConnectionString = "...";
    o.Name = "work-items";
});
```

### AzureStorageQueue

Queue using Azure Storage Queues (separate package):

[View source](https://github.com/FoundatioFx/Foundatio.AzureStorage/blob/main/src/Foundatio.AzureStorage/Queues/AzureStorageQueue.cs)

```csharp
// dotnet add package Foundatio.AzureStorage

using Foundatio.AzureStorage.Queues;

var queue = new AzureStorageQueue<WorkItem>(o => {
    o.ConnectionString = "...";
    o.Name = "work-items";
});
```

### SQSQueue

Queue using AWS SQS (separate package):

[View source](https://github.com/FoundatioFx/Foundatio.AWS/blob/main/src/Foundatio.AWS/Queues/SQSQueue.cs)

```csharp
// dotnet add package Foundatio.AWS

using Foundatio.Queues;

var queue = new SQSQueue<WorkItem>(o => o
    .ConnectionString("...")
    .Name("work-items"));
```

## Queue Entry Lifecycle

Each dequeued message goes through a lifecycle:

```txt
                    ┌─────────┐
                    │ Queued  │
                    └────┬────┘
                         │
                         ▼
              ┌──────────────────┐
              │ Dequeued/Working │
              └────┬─────────────┘
                   │
                   ▼
            ┌──────────────┐
            │  Processing  │
            └──┬────────┬──┘
               │        │
        Success│        │Failure
               │        │
               ▼        ▼
          ┌────────┐  ┌───────────┐
          │Complete│  │ Abandoned │
          └────────┘  └─────┬─────┘
                            │
                            ▼
                       ┌─────────┐
                       │ Retry?  │
                       └──┬───┬──┘
                   Yes    │   │    No
                          │   │
                          ▼   ▼
                    ┌─────────┐  ┌──────────────┐
                    │ Queued  │  │ Dead Letter  │
                    └─────────┘  └──────────────┘
```

### Completing Entries

Mark an entry as successfully processed:

```csharp
var entry = await queue.DequeueAsync();
if (entry is null)
    return;

try
{
    await ProcessAsync(entry.Value);
    await entry.CompleteAsync();
}
catch
{
    await entry.AbandonAsync();
    throw;
}
```

### Abandoning Entries

Return an entry to the queue for retry:

```csharp
var entry = await queue.DequeueAsync();
if (entry is null)
    return;

if (!CanProcess(entry.Value))
{
    // Return to queue for later processing
    await entry.AbandonAsync();
    return;
}
```

### Lock Renewal

When processing takes longer than the `WorkItemTimeout`, the queue entry's lock may expire, causing another worker to pick up the same item. Use `RenewLockAsync` to extend the lock duration.

**Why lock renewal matters:**

- Prevents duplicate processing when work takes longer than expected
- Avoids entries being re-queued while still being processed
- Essential for variable-duration workloads

::: tip Recommended Approach
Use `QueueJobBase<T>` for queue processing (see [Jobs - Queue Processor Jobs](/guide/jobs#queue-processor-jobs)). For manual processing, call `RenewLockAsync()` periodically within your processing logic.
:::

**Best practices for `WorkItemTimeout`:**

- Set `WorkItemTimeout` to your typical processing time plus padding (e.g., 2x normal duration)
- Call `RenewLockAsync()` before the timeout expires if processing takes longer than expected
- Monitor your processing times to adjust the timeout appropriately

#### Manual Renewal in Queue Jobs

For long-running operations in a `QueueJobBase<T>`, renew the lock during processing:

```csharp
public class VideoProcessorJob : QueueJobBase<VideoWorkItem>
{
    private readonly IVideoService _videoService;

    public VideoProcessorJob(IQueue<VideoWorkItem> queue, IVideoService videoService)
        : base(queue) => _videoService = videoService;

    protected override async Task<JobResult> ProcessQueueEntryAsync(
        QueueEntryContext<VideoWorkItem> context)
    {
        var workItem = context.QueueEntry.Value;
        var startTime = DateTime.UtcNow;

        try
        {
            // Start processing
            await _videoService.StartProcessingAsync(workItem.VideoId);

            // Renew lock if processing is taking longer than expected
            if (DateTime.UtcNow - startTime > TimeSpan.FromMinutes(3))
            {
                await context.QueueEntry.RenewLockAsync();
            }

            await _videoService.CompleteProcessingAsync(workItem.VideoId);
            return JobResult.Success;
        }
        catch (Exception ex)
        {
            return JobResult.FromException(ex);
        }
    }
}
```

::: warning Manual Lock Renewal
Most processing should complete within the `WorkItemTimeout`. If you regularly need lock renewal, increase the `WorkItemTimeout` instead. Manual renewal should only be used for truly variable-duration workloads where you cannot predict processing time accurately.
:::

#### Ensuring Single Processing with GetQueueEntryLockAsync

Override `GetQueueEntryLockAsync` to acquire a distributed lock based on a unique value from the work item. This guarantees that even if the same item is enqueued multiple times (e.g., due to retries or system failures), only one instance will process it at a time.

**When to use this:**

- Processing must be guaranteed to occur only once per unique identifier
- Work items can be re-queued due to failures, but duplicate processing would cause issues
- You need to lock on a business key (e.g., user ID, order ID) rather than the queue entry ID

```csharp
public class OrderProcessorJob : QueueJobBase<OrderWorkItem>
{
    private readonly ILockProvider _lockProvider;
    private readonly IOrderService _orderService;

    public OrderProcessorJob(
        IQueue<OrderWorkItem> queue,
        ILockProvider lockProvider,
        IOrderService orderService) : base(queue)
    {
        _lockProvider = lockProvider;
        _orderService = orderService;
    }

    // Override to lock on the order ID instead of the queue entry ID
    protected override Task<ILock?> GetQueueEntryLockAsync(
        IQueueEntry<OrderWorkItem> queueEntry,
        CancellationToken cancellationToken = default)
    {
        // Lock on the business key (order ID) to prevent concurrent processing
        // of the same order across all queue entries
        string lockKey = $"order:{queueEntry.Value.OrderId}";
        return _lockProvider.TryAcquireAsync(lockKey, TimeSpan.FromMinutes(5), cancellationToken);
    }

    protected override async Task<JobResult> ProcessQueueEntryAsync(
        QueueEntryContext<OrderWorkItem> context)
    {
        // This will only execute if we successfully acquired the lock
        // Multiple queue entries for the same order will be serialized
        var orderId = context.QueueEntry.Value.OrderId;

        await _orderService.ProcessAsync(orderId, context.CancellationToken);
        return JobResult.Success;
    }
}
```

**How it works:**

1. When `QueueJobBase` dequeues an entry, it calls `GetQueueEntryLockAsync` before processing
2. If the lock cannot be acquired (returns `null`), the entry is abandoned and returned to the queue
3. If the lock acquisition throws an exception (e.g., network failure), the entry is abandoned and a `JobResult.FromException` is returned
4. If the lock is acquired, processing continues and the lock is automatically released after completion
5. The lock is also used for manual renewal within `ProcessQueueEntryAsync` via `await context.QueueEntry.RenewLockAsync()`

::: tip Lock Provider Selection
Use a distributed lock provider (e.g., `CacheLockProvider` with Redis) in production to coordinate across multiple instances. For single-instance scenarios, `CacheLockProvider` with `InMemoryCacheClient` is sufficient.
:::

## Processing Patterns

::: tip Recommended Approach
For production applications, use `QueueJobBase<T>` with `Foundatio.Extensions.Hosting` for reliable, automatic background processing. See [Jobs - Queue Processor Jobs](/guide/jobs#queue-processor-jobs) for details. The patterns below are for advanced scenarios or custom integrations.
:::

### Simple Processing Loop

```csharp
while (!cancellationToken.IsCancellationRequested)
{
    var entry = await queue.DequeueAsync(cancellationToken);
    if (entry == null)
        continue;

    try
    {
        await ProcessAsync(entry.Value);
        await entry.CompleteAsync();
    }
    catch (Exception ex)
    {
        _logger.LogError(ex, "Failed to process {Id}", entry.Value.Id);
        await entry.AbandonAsync();
    }
}
```

### Using StartWorkingAsync

Simplified background processing:

```csharp
// Start processing in background
await queue.StartWorkingAsync(
    async (entry, ct) =>
    {
        await ProcessAsync(entry.Value);
    },
    autoComplete: true,  // Automatically complete on success
    cancellationToken
);
```

#### Worker Error Handling

`InMemoryQueue` workers started with `StartWorkingAsync` keep running through transient failures. Other providers get the same behavior when they delegate to `QueueBase.StartWorker`:

| Failure | What the worker does | Counted in `QueueStats.Errors` |
|---------|---------------------|--------------------------------|
| Queue setup or dequeue throws (network, provider outage, throwing `Dequeued` handler) | Logs the error and waits before the next dequeue: about 1s, doubling up to 30s, with jitter retained at the cap. The delay resets after a dequeue that doesn't throw. | Yes |
| Your handler throws | Logs the error and attempts to abandon the entry (unless your handler already completed or abandoned it) so it is retried or dead-lettered. | Yes |
| Abandon or auto-complete throws | Retries through the queue's resilience policy, then logs any remaining failure and keeps working. An unsettled entry can be redelivered after its lock expires. | Auto-complete failures that escape the policy only |
| The worker's cancellation token is cancelled, or the queue is disposed | Stops. A handler that throws `OperationCanceledException` because of that cancellation isn't counted, and the worker attempts to abandon its entry. | No |

Because entries can be redelivered after a failed complete or abandon, handlers should be idempotent.

`StartWorkingAsync` performs the initial queue setup before starting the worker. If that setup fails, the exception reaches the caller. Once running, the worker rechecks setup after a failed dequeue so providers can recover after invalidating cached queue state. Settlement uses the policy from the queue options, including an explicit `IHaveResiliencePolicyProvider` implementation. Already completed or abandoned entries skip the policy.

## Queue Entry Options

Configure enqueue behavior:

```csharp
await queue.EnqueueAsync(new WorkItem { Id = 1 }, new QueueEntryOptions
{
    UniqueId = "unique-id",           // Entry ID / dedupe key (provider dependent, see provider gaps)
    CorrelationId = "request-123",    // For tracing
    GroupId = "tenant-123",           // Group / tenant key (see Message Groups below)
    DeliveryDelay = TimeSpan.FromMinutes(5),  // Delayed delivery (SQS: clamped to 15 minutes)
    Properties = new Dictionary<string, string>
    {
        ["priority"] = "high"         // Custom metadata, returned on entry.Properties
    }
});
```

`EnqueueAsync` never modifies the options you pass in, so one instance can be reused. `Enqueuing` handlers get a per-message copy with the resolved `GroupId`, `Activity.Current.Id` as `CorrelationId` when you don't set one (the id of the `Enqueue` activity when a listener samples it), and the W3C `traceparent`, `tracestate` and `baggage` properties. See [Distributed Tracing](/guide/distributed-tracing).

## Message Groups

`QueueEntryOptions.GroupId` tags a message with a logical group, typically a tenant or customer id. Dequeued entries expose it as `IQueueEntry.GroupId`.

```csharp
// Per call
await queue.EnqueueAsync(importRequest, new QueueEntryOptions { GroupId = importRequest.TenantId });

// Or derive it from the payload once, so call sites stay unchanged
var queue = new InMemoryQueue<ImportRequest>(o => o.GroupId(r => r.TenantId));
await queue.EnqueueAsync(importRequest); // GroupId = importRequest.TenantId
```

A non-empty explicit `QueueEntryOptions.GroupId` wins over the resolver. Return `null` from the resolver to enqueue without a group; an empty explicit value invokes the resolver.

The group id is a hint. The message is delivered correctly whether or not the provider uses it, and what the provider does with it differs:

| Provider | What `GroupId` does |
|----------|---------------------|
| SQS standard queue | Sent as `MessageGroupId`. Enables [SQS fair queues](https://docs.aws.amazon.com/AWSSimpleQueueService/latest/SQSDeveloperGuide/sqs-fair-queues.html): a noisy tenant's messages are deprioritized so other tenants keep low latency. No ordering is implied. |
| SQS FIFO queue (`.fifo`) | Sent as `MessageGroupId`. Messages in the same group are delivered one at a time, in order. Required by SQS. |
| Azure Service Bus | Sent as `SessionId`. On session-enabled queues (`RequiresSession`), messages are ordered per group, one at a time per group, and a group id (at most 128 characters) is required; `RetryDelay` is not applied so an abandoned message is retried before later messages in its group. Other queues ignore it. |
| InMemory, Redis, Azure Storage | Stored with the message and returned on `entry.GroupId`. It does not affect delivery order or fairness. |
| Azure Storage (legacy compatibility mode) | Not stored, like `CorrelationId` and `Properties`. |

::: warning
`GroupId` only changes delivery on SQS and session-enabled Service Bus queues. Other queues store it (custom providers may ignore it) and log a single debug message the first time a group id is enqueued.
:::

See [Provider Behavioral Gaps](/guide/provider-behavioral-gaps) for the full comparison and [AWS](/guide/implementations/aws) for SQS fair queue guidance.

## Queue Events

Subscribe to queue lifecycle events:

```csharp
var queue = new InMemoryQueue<WorkItem>();

queue.Enqueuing.AddHandler((sender, args) =>
{
    _logger.LogInformation("Enqueuing: {Data}", args.Data);
    return Task.CompletedTask;
});

queue.Enqueued.AddHandler((sender, args) =>
{
    _logger.LogInformation("Enqueued: {Id}", args.Entry.Id);
    return Task.CompletedTask;
});

queue.Dequeued.AddHandler((sender, args) =>
{
    _logger.LogInformation("Dequeued: {Id}", args.Entry.Id);
    return Task.CompletedTask;
});

queue.Completed.AddHandler((sender, args) =>
{
    _logger.LogInformation("Completed: {Id}", args.Entry.Id);
    return Task.CompletedTask;
});

queue.Abandoned.AddHandler((sender, args) =>
{
    _logger.LogWarning("Abandoned: {Id}", args.Entry.Id);
    return Task.CompletedTask;
});

queue.QueueDeleted.AddHandler((sender, args) =>
{
    _logger.LogInformation("Queue deleted");
    return Task.CompletedTask;
});
```

## Queue Behaviors

Extend queue functionality with behaviors. Behaviors hook into queue events to add cross-cutting concerns like logging, metrics, or deduplication.

### Creating Custom Behaviors

```csharp
public class LoggingQueueBehavior<T> : QueueBehaviorBase<T> where T : class
{
    private readonly ILogger _logger;

    public LoggingQueueBehavior(ILogger logger) => _logger = logger;

    protected override Task OnEnqueued(object sender, EnqueuedEventArgs<T> args)
    {
        _logger.LogInformation("Enqueued {Id}", args.Entry.Id);
        return Task.CompletedTask;
    }

    protected override Task OnDequeued(object sender, DequeuedEventArgs<T> args)
    {
        _logger.LogInformation("Dequeued {Id}", args.Entry.Id);
        return Task.CompletedTask;
    }

    protected override Task OnCompleted(object sender, CompletedEventArgs<T> args)
    {
        _logger.LogInformation("Completed {Id} in {Duration}ms",
            args.Entry.Id, args.Entry.ProcessingTime.TotalMilliseconds);
        return Task.CompletedTask;
    }

    protected override Task OnAbandoned(object sender, AbandonedEventArgs<T> args)
    {
        _logger.LogWarning("Abandoned {Id}, attempt {Attempt}",
            args.Entry.Id, args.Entry.Attempts);
        return Task.CompletedTask;
    }

    protected override Task OnQueueDeleted(object sender, QueueDeletedEventArgs<T> args)
    {
        _logger.LogInformation("Queue deleted");
        return Task.CompletedTask;
    }
}

// Attach to queue
queue.AttachBehavior(new LoggingQueueBehavior<WorkItem>(logger));
```

### Built-in: Duplicate Detection Behavior

Foundatio includes `DuplicateDetectionQueueBehavior<T>` to prevent duplicate messages from being enqueued. This is useful for scenarios where the same work item might be submitted multiple times.

```csharp
// Your message must implement IHaveUniqueIdentifier
public class OrderWorkItem : IHaveUniqueIdentifier
{
    public int OrderId { get; set; }
    public string UniqueIdentifier => $"order:{OrderId}";
}

// Attach the behavior
var cache = new InMemoryCacheClient();
queue.AttachBehavior(new DuplicateDetectionQueueBehavior<OrderWorkItem>(
    cache,
    loggerFactory,
    detectionWindow: TimeSpan.FromMinutes(10)  // How long to remember seen IDs
));

// Duplicates are automatically discarded
await queue.EnqueueAsync(new OrderWorkItem { OrderId = 123 }); // ✅ Enqueued
await queue.EnqueueAsync(new OrderWorkItem { OrderId = 123 }); // ❌ Discarded (duplicate)
await queue.EnqueueAsync(new OrderWorkItem { OrderId = 456 }); // ✅ Enqueued
```

**How it works:**

1. On enqueue, the behavior checks if the `UniqueIdentifier` exists in the cache
2. If found, the message is discarded (not enqueued)
3. If not found, the identifier is cached with the specified TTL
4. On dequeue, the identifier is removed from the cache (allowing re-submission)

### Behavior Attachment Rules

Each behavior instance can only be attached to a single queue. Attempting to attach the same behavior instance to multiple queues or attaching it twice to the same queue throws a `QueueException`. This prevents subtle bugs where event handlers could fire against the wrong queue reference.

```csharp
// ✅ Correct: separate instances for each queue
queue1.AttachBehavior(new LoggingQueueBehavior<WorkItem>(logger));
queue2.AttachBehavior(new LoggingQueueBehavior<WorkItem>(logger));

// ❌ Throws QueueException: same instance attached twice
var behavior = new LoggingQueueBehavior<WorkItem>(logger);
queue1.AttachBehavior(behavior);
queue2.AttachBehavior(behavior); // throws QueueException
```

### Attaching Multiple Behaviors

You can attach multiple different behavior instances to a single queue:

```csharp
var queue = new InMemoryQueue<WorkItem>(o => o
    .Behaviors(
        new LoggingQueueBehavior<WorkItem>(logger),
        new DuplicateDetectionQueueBehavior<WorkItem>(cache, loggerFactory),
        new MetricsQueueBehavior<WorkItem>(metrics)
    ));
```

## Queue Statistics

Monitor queue health:

```csharp
var stats = await queue.GetQueueStatsAsync();

Console.WriteLine($"Queued: {stats.Queued}");
Console.WriteLine($"Working: {stats.Working}");
Console.WriteLine($"Dead Letter: {stats.Deadletter}");
Console.WriteLine($"Enqueued: {stats.Enqueued}");
Console.WriteLine($"Dequeued: {stats.Dequeued}");
Console.WriteLine($"Completed: {stats.Completed}");
Console.WriteLine($"Abandoned: {stats.Abandoned}");
Console.WriteLine($"Errors: {stats.Errors}");
Console.WriteLine($"Timeouts: {stats.Timeouts}");
```

## Dead Letter Queue

Handle failed messages that have exceeded the retry limit:

```csharp
// Get dead letter items
var deadLetters = await queue.GetDeadletterItemsAsync();

foreach (var item in deadLetters)
{
    _logger.LogWarning("Dead letter: {Id}", item.Id);

    // Optionally re-queue for retry
    await queue.EnqueueAsync(item);
}
```

### When Messages Go to Dead Letter

Messages are moved to the dead letter queue when:

1. The message has been abandoned more times than the configured `Retries` count
2. Processing repeatedly fails and the retry limit is exhausted

### Monitoring Dead Letters

```csharp
var stats = await queue.GetQueueStatsAsync();
if (stats.Deadletter > 0)
{
    _logger.LogWarning("Dead letter queue has {Count} items", stats.Deadletter);
    // Alert operations team, trigger investigation
}
```

### Poison Message Handling

When a message cannot be deserialized during dequeue (e.g., corrupted data, schema changes, or serializer misconfiguration), all Foundatio queue implementations handle it gracefully:

1. **The deserialization exception is caught** and logged as a warning with the message ID and current attempt count
2. **The message is abandoned** through the normal `AbandonAsync` flow, which increments the attempt counter and applies retry delay/backoff
3. **`null` is returned** from `DequeueAsync`, so the consumer never sees the undeserializable message
4. **After exhausting retries**, the message is moved to the dead letter queue through the standard dead-lettering path

This approach gives operators a window to fix transient issues (such as a missing `JsonConverter` or incorrect serializer configuration) before messages are permanently dead-lettered. If the serializer configuration is corrected and redeployed before retries are exhausted, the message will deserialize successfully on the next attempt.

```text
Dequeue → Deserialize fails → Abandon (attempt incremented)
  → Still has retries? → Re-queued with backoff delay
  → Retries exhausted? → Moved to dead letter queue
```

## Retry Policies

All Foundatio queue implementations share common retry behavior configured via `SharedQueueOptions`:

| Option | Default | Description |
|--------|---------|-------------|
| `Retries` | 2 | Maximum number of retry attempts before dead-lettering |
| `WorkItemTimeout` | 5 minutes | How long a worker can hold a message before it's considered abandoned |

### WorkItemTimeout Best Practices

The `WorkItemTimeout` determines how long a dequeued entry stays locked before being considered abandoned and returned to the queue for retry. Setting this value correctly is critical for reliable queue processing.

**Guidelines for setting `WorkItemTimeout`:**

```csharp
var queue = new RedisQueue<WorkItem>(o =>
{
    // For predictable workloads: typical duration + padding
    // Example: If processing takes 2 minutes, set to 4-5 minutes
    o.WorkItemTimeout = TimeSpan.FromMinutes(5);

    // For variable workloads: maximum expected duration + buffer
    // Example: If processing can take up to 10 minutes, set to 15 minutes
    o.WorkItemTimeout = TimeSpan.FromMinutes(15);
});
```

**Sizing recommendations:**

- **Fast operations (< 30 seconds)**: Set to 1-2 minutes to allow for retries without long delays
- **Standard operations (1-5 minutes)**: Set to 2x your average processing time (e.g., 3 minutes avg → 6 minute timeout)
- **Long operations (> 5 minutes)**: Set to 1.5x your maximum expected time, but consider using manual lock renewal if highly variable
- **Always include padding**: Account for network latency, temporary slowdowns, and system load

**What happens when timeout expires:**

1. The queue entry lock is released
2. Another worker can pick up the same entry
3. The original worker may still be processing (potentially duplicate work)
4. Entry's `Attempts` counter increments
5. After `Retries` attempts, the entry moves to the dead letter queue

::: warning Timeout Too Short
If `WorkItemTimeout` is too short, entries will be re-queued before processing completes, leading to duplicate processing attempts and wasted resources.
:::

::: tip Monitoring and Adjustment
Monitor your queue processing times and adjust `WorkItemTimeout` based on actual metrics. Use Application Insights, logging, or custom telemetry to track processing duration over time.
:::

### InMemoryQueue Retry Options

The in-memory queue provides additional retry configuration:

```csharp
var queue = new InMemoryQueue<WorkItem>(o =>
{
    o.Retries = 3;                              // Max retry attempts
    o.RetryDelay = TimeSpan.FromMinutes(1);     // Base delay between retries
    o.RetryMultipliers = new[] { 1, 3, 5, 10 }; // Exponential backoff multipliers
});
```

**Retry delay calculation:** `RetryDelay × RetryMultipliers[attempt - 1]`

For example, with defaults:

- 1st retry: 1 minute × 1 = 1 minute
- 2nd retry: 1 minute × 3 = 3 minutes
- 3rd retry: 1 minute × 5 = 5 minutes
- 4th+ retry: 1 minute × 10 = 10 minutes

### Provider-Specific Retry Behavior

| Provider | Retry Mechanism | Dead Letter Support |
|----------|-----------------|---------------------|
| InMemoryQueue | Built-in with configurable backoff | In-memory dead letter queue |
| RedisQueue | Built-in with configurable backoff | Redis-backed dead letter queue |
| AzureServiceBusQueue | Scheduled retry copy, or immediate abandon on session or duplicate-detection queues | Native DLQ with message metadata |
| AzureStorageQueue | Built-in retries | Poison message queue |
| SQSQueue | Native SQS redrive policy plus Foundatio client-side retries | Separate `-deadletter` queue created by Foundatio (native redrive policy) |

## Message Size Limits

Different queue providers have different message size limits. Understanding these limits is crucial for designing your message contracts.

| Provider | Max Message Size | Notes |
|----------|------------------|-------|
| InMemoryQueue | Limited by available memory | No practical limit |
| RedisQueue | 512 MB (Redis limit) | Recommended: < 1 MB for performance |
| AzureServiceBusQueue | 256 KB (Standard) / 100 MB (Premium) | Use claim check pattern for large payloads |
| AzureStorageQueue | 64 KB | Base64 encoded, effective ~48 KB |
| SQSQueue | 1 MiB (1,048,576 bytes) | Use S3 for larger messages |

### Best Practice: Keep Messages Small

```csharp
// ✅ Good: Small message with reference
public record ProcessImageWorkItem
{
    public required string ImageBlobPath { get; init; }  // Reference to storage
    public required string OutputPath { get; init; }
    public required ImageProcessingOptions Options { get; init; }
}

// ❌ Bad: Large payload in message
public record ProcessImageWorkItem
{
    public required byte[] ImageData { get; init; }  // Could be megabytes!
    public required ImageProcessingOptions Options { get; init; }
}
```

### Claim Check Pattern for Large Payloads

When you need to process large data, store it externally and pass a reference:

```csharp
// Store large data in blob storage
var blobPath = $"work-items/{Guid.NewGuid()}.json";
await fileStorage.SaveObjectAsync(blobPath, largePayload);

// Enqueue reference only
await queue.EnqueueAsync(new WorkItem
{
    PayloadPath = blobPath,
    PayloadSize = largePayload.Length
});

// In worker: retrieve the payload
var entry = await queue.DequeueAsync();
var payload = await fileStorage.GetObjectAsync<LargePayload>(entry.Value.PayloadPath);
await ProcessAsync(payload);
await entry.CompleteAsync();

// Clean up blob after processing
await fileStorage.DeleteFileAsync(entry.Value.PayloadPath);
```

## Dependency Injection

### Basic Registration

```csharp
// In-memory (development)
services.AddSingleton<IQueue<WorkItem>>(sp =>
    new InMemoryQueue<WorkItem>());

// Redis (production)
services.AddSingleton<IQueue<WorkItem>>(sp =>
    new RedisQueue<WorkItem>(o => {
        o.ConnectionMultiplexer = sp.GetRequiredService<IConnectionMultiplexer>();
        o.Name = "work-items";
    }));
```

::: tip Automatic Queue Processing
For automatic background processing of queue items, use `QueueJobBase<T>` with `Foundatio.Extensions.Hosting`. See [Jobs - Queue Processor Jobs](/guide/jobs#queue-processor-jobs) for details.

```csharp
// Register queue and processor job
services.AddSingleton<IQueue<OrderWorkItem>>(sp => new InMemoryQueue<OrderWorkItem>());
services.AddJob<OrderProcessorJob>();  // Automatically processes queue items
```

### Multiple Queues

```csharp
services.AddSingleton<IQueue<OrderWorkItem>>(sp =>
    new InMemoryQueue<OrderWorkItem>(o => o.Name = "orders"));

services.AddSingleton<IQueue<EmailWorkItem>>(sp =>
    new InMemoryQueue<EmailWorkItem>(o => o.Name = "emails"));
```

## Queue Exceptions

Queue operations throw `QueueException` for queue-specific error conditions. This provides a consistent, predictable exception type across all queue implementations (in-memory, Redis, Azure, AWS, etc.).

```csharp
using Foundatio.Queues;

try
{
    // Attempting to reuse a behavior instance throws QueueException
    var behavior = new LoggingQueueBehavior<WorkItem>(logger);
    queue1.AttachBehavior(behavior);
    queue2.AttachBehavior(behavior); // throws QueueException
}
catch (QueueException ex)
{
    logger.LogError(ex, "Queue operation failed: {Message}", ex.Message);
}
```

## Cancellation Token Behavior

Understanding how cancellation tokens are handled internally is important for building reliable queue consumers.

### Resource Creation Uses Disposal Token

When you call `EnqueueAsync`, `DequeueAsync`, or `GetDeadletterItemsAsync`, the queue may need to create infrastructure (e.g., SQS queues, Azure Service Bus queues, Redis streams). These setup operations use an internal disposal token — **not** the caller's cancellation token. This means:

- **Queue creation only aborts when the queue is disposed**, never because a single caller cancelled their operation.
- A cancelled `DequeueAsync` call (e.g., from a zero timeout) will not prevent queue creation from completing.
- Multiple concurrent callers cannot interfere with each other's setup.

### Linked Cancellation for Operations

The caller's cancellation token is combined with the disposal token into a linked token for the actual operation (dequeue, deadletter retrieval, etc.). This means:

- Operations cancel when **either** the caller cancels **or** the queue is disposed.
- Graceful shutdown via `Dispose()` cancels all in-flight operations promptly.

```csharp
// This will never prevent queue creation, even though it times out immediately
var entry = await queue.DequeueAsync(TimeSpan.Zero);

// The cancellation token only affects the dequeue wait, not infrastructure setup
using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
var entry = await queue.DequeueAsync(cts.Token);
```

### For Implementation Authors

If you are writing a custom `IQueue<T>` implementation by extending `QueueBase<T>`:

- **`EnsureQueueCreatedAsync`** always receives `DisposedCancellationToken`. Use it for all setup operations (lock acquisition, API calls, etc.). The shared worker calls it again after a failed dequeue and retries if setup itself fails.
- **`DequeueImplAsync`** receives a linked token (caller + disposal). Respect it for the wait/poll operation.
- **`EnqueueImplAsync`** does not receive a cancellation token — keep enqueue fast and non-blocking.
- **`StartWorkingImpl`** should call `StartWorker(handler, autoComplete, cancellationToken)` to use the shared loop (see [Worker Error Handling](#worker-error-handling)). Report `WorkerErrorCount` as `QueueStats.Errors` and call `ResetWorkerErrorCount()` when stats are reset. Provider-specific workers can record errors with `IncrementWorkerErrorCount()`.

## Best Practices

### 1. Proper Resource Disposal

Queues implement `IDisposable` and should be properly disposed:

```csharp
// ✅ Good: Using statement for short-lived queues
await using var queue = new InMemoryQueue<WorkItem>();
await queue.EnqueueAsync(new WorkItem { Id = 1 });

// ✅ Good: DI container manages lifetime
services.AddSingleton<IQueue<WorkItem>>(sp =>
    new InMemoryQueue<WorkItem>());

// ❌ Bad: Not disposing
var queue = new InMemoryQueue<WorkItem>();
// ... use queue
// Queue is never disposed, resources leak
```

### 2. Use Typed Messages

```csharp
// ✅ Good: Typed, versioned messages
public record OrderWorkItem
{
    public int Version { get; init; } = 1;
    public required int OrderId { get; init; }
    public required DateTime CreatedAt { get; init; }
}

// ❌ Bad: Generic, untyped
public class WorkItem
{
    public object Data { get; set; }
}
```

### 2. Handle Idempotency

```csharp
var entry = await queue.DequeueAsync();
if (entry is null)
    return;

// Check if already processed
if (await _processedIds.ContainsAsync(entry.Value.Id))
{
    await entry.CompleteAsync();
    return;
}

// Process
await ProcessAsync(entry.Value);

// Mark as processed
await _processedIds.AddAsync(entry.Value.Id);
await entry.CompleteAsync();
```

### 3. Set Appropriate Timeouts

```csharp
var queue = new RedisQueue<WorkItem>(o => {
    o.WorkItemTimeout = TimeSpan.FromMinutes(5);  // How long to process
    o.RetryDelay = TimeSpan.FromSeconds(30);      // Delay before retry
    o.Retries = 3;                                 // Max retries
});
```

### 4. Monitor Queue Depth

```csharp
var stats = await queue.GetQueueStatsAsync();
if (stats.Queued > 1000)
{
    _logger.LogWarning("Queue depth is high: {Depth}", stats.Queued);
    // Consider scaling workers
}
```

### 5. Use Delayed Delivery for Scheduling

```csharp
// Schedule for later
await queue.EnqueueAsync(reminder, new QueueEntryOptions
{
    DeliveryDelay = TimeSpan.FromHours(24)
});
```

::: warning
Native delivery delay limits vary by provider. SQS clamps a per-message delay to 15 minutes (900 seconds) and rejects a positive delay on FIFO queues, and `RedisQueue` does not support `DeliveryDelay`. See [Provider Behavioral Gaps](/guide/provider-behavioral-gaps#delivery-delay-delayuntilutc) before relying on long delays.
:::

## Queue Name vs Queue ID

Every queue has two distinct identifiers that serve different purposes:

| Property | Purpose | Stable across restarts? | Shared across processes? |
|----------|---------|------------------------|--------------------------|
| `Name` | Identifies the queue in the **backing store** (Redis key prefix, SQS queue name, etc.) | ✅ Yes | ✅ Yes — two processes with the same `Name` share the same data |
| `QueueId` | Runtime **instance identifier** used only for logging and diagnostics | ❌ No (random suffix by default) | N/A — never used for data routing |

**`Name`** is what controls which data is read and written. All distributed queue implementations (Redis, SQS, Azure Service Bus, Azure Storage) route messages based on `Name`, not `QueueId`. Two processes or application restarts using the same `Name` will naturally share queue data and continue from where the other left off.

**`QueueId`** exists purely so that multiple queue instances within the same process (e.g., priority queues or keyed queues) produce distinguishable log output. It has no effect on the backing store.

::: tip Sharing queues across processes
If you want multiple processes (or application restarts) to share a queue, just ensure they all configure the same `Name` value. The default is `typeof(T).Name` (the message type name), so it is consistent by default as long as you use the same message type.

```csharp
// Both processes use the same Name → they share the same queue in Redis
var queue = new RedisQueue<WorkItem>(o => {
    o.ConnectionMultiplexer = redis;
    o.Name = "work-items";  // This is the stable backing-store identifier
});
```
:::

::: info InMemoryQueue
`InMemoryQueue` is an in-process implementation only. It cannot share data across processes regardless of `Name` or `QueueId`. Use a distributed implementation (Redis, SQS, Azure) for cross-process sharing.
:::

## Next Steps

- [Jobs](./jobs) - Queue processor jobs for automatic background processing with `QueueJobBase<T>`
- [Messaging](./messaging) - Pub/sub for event-driven patterns
- [Locks](./locks) - Coordinate queue processing across instances
- [Serialization](./serialization) - Serializer configuration and performance
