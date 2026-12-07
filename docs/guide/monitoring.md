# Monitoring Messages and Jobs

See what your messages and durable jobs are doing across every instance: what is running now and how far it has got, what finished recently and why it failed, rolling counts for every message type and job, how many messages wait in each queue, and how many jobs are in each state. `IWorkMonitor` returns all of it in one call, ready for a dashboard to poll every few seconds. Foundatio provides the API, not a dashboard UI.

Every process tracks its own messages and jobs, whether or not you add monitoring. `AddFoundatioMonitoring` adds `IWorkMonitor` to read that data. With a shared cache, each instance also writes a snapshot of it there, so the monitor shows every instance.

## Setup

### One instance

```csharp
using Foundatio.Monitoring;             // IWorkMonitor, WorkKind, WorkOutcome

builder.Services.AddFoundatioMessaging(m => m
    .UseInMemory()
    .AddConsumer<ImportCatalogHandler>());
builder.Services.AddFoundatioJobs(j => j
    .UseInMemory()
    .AddJob<GenerateReportJob>());

builder.Services.AddFoundatioMonitoring();
```

Without a cache, the monitor shows only the process that reads it.

### Every instance, with Redis

Give monitoring an `ICacheClient` that every instance reaches. `UseCache()` takes the one registered in DI:

```csharp
builder.Services.AddSingleton<IConnectionMultiplexer>(await ConnectionMultiplexer.ConnectAsync("localhost"));
builder.Services.AddSingleton<ICacheClient>(sp => new RedisCacheClient(o => o.ConnectionMultiplexer(sp.GetRequiredService<IConnectionMultiplexer>())));

builder.Services.AddFoundatioMessaging(m => m
    .UseRedis()
    .UseServiceName("catalog")
    .AddConsumer<ImportCatalogHandler>());
builder.Services.AddFoundatioJobs(j => j
    .UseRedis()
    .AddJob<GenerateReportJob>());

builder.Services.AddFoundatioMonitoring(m => m.UseCache());
```

- `UseCache(cache)` takes a cache you create and dispose yourself; `UseCache(sp => ...)` one that monitoring creates and disposes. With `UseCache()` and no `ICacheClient` registered, the host fails to start (in a process without handlers or jobs, reading the monitor throws instead).
- Each instance that handles messages or runs jobs writes its snapshot every `SnapshotInterval` (5 seconds), and sooner, at most about once a second, when work starts to show as active, finishes visibly or reports progress. A snapshot expires after three intervals, so an instance that crashes drops out within 15 seconds. One that shuts down gracefully removes its snapshot at once.
- A failed write is logged and retried; it never affects message handling or jobs.
- A process that registers no handlers and no jobs, such as a dashboard, writes nothing but reads every instance. To show backlog and job counts, it needs messaging and jobs configured on the same transport and store, without handlers.
- Use a cache that all instances share. With `HybridCacheClient` or `InMemoryCacheClient`, each instance reads its own local copy, so the monitor shows stale or partial data.

### Options

```csharp
builder.Services.AddFoundatioMonitoring(m => m
    .UseCache()
    .Configure(o =>
    {
        o.SnapshotInterval = TimeSpan.FromSeconds(10);
        o.ActiveThreshold = TimeSpan.FromSeconds(2);
        o.KeyPrefix = "catalog:monitoring";
    }));
```

| Option | Default | |
|---|---|---|
| `SnapshotInterval` | 5 seconds | How often each instance writes its snapshot. Backlog and job counts are cached this long. |
| `SnapshotExpiry` | 3 × the interval | How long a snapshot lasts; must be longer than the interval. |
| `ActiveThreshold` | 1 second | How long work runs before it shows as active. |
| `RecentCapacity` | 100 | Finished items each instance keeps. |
| `StatsWindow` | 5 minutes | How far back stats reach, in one-minute buckets. |
| `KeyPrefix` | `foundatio:monitoring` | Cache keys: `{prefix}:instances` and `{prefix}:instance:{id}`. |
| `ServiceName` | the messaging service name, then the application name | The service an instance shows under. |

## What is tracked

- **Active work**: each message being handled and each job running, with its id, message type or job name, source, handler, attempt, correlation id, start time and last progress. It shows once it has run for `ActiveThreshold`, or as soon as it reports progress, so the monitor isn't flooded by messages that take a few milliseconds.
- **Recent work**: the last `RecentCapacity` items each instance finished, with their outcome, duration and error. It keeps work that showed as active, and every retry, failure, dead letter and cancellation, however fast.
- **Stats**: rolling counts over `StatsWindow` for each message type on each source, and each job name. They count all work, including messages too fast to show as active: how many succeeded, were retried, failed, were dead-lettered, cancelled or skipped, how many run now, and the average and longest duration.

| Outcome | Messages | Jobs |
|---|---|---|
| `Succeeded` | Every handler returned and the message was completed | The job returned |
| `Retried` | A handler threw or called `Retry`, or a queue had no handler for the type | The job threw and will run again |
| `Failed` | Completing or dead-lettering the message failed, so it will be delivered again | The job used up its attempts, or could not start |
| `DeadLettered` | Moved to the dead-letter queue | — |
| `Cancelled` | Interrupted by shutdown or a lost lease; it is delivered again | Cancelled, or interrupted by shutdown or a lost lease |
| `Skipped` | Completed without a handler: none on the subscription for the type, or it expired | — |

Payloads and headers are never recorded. An error is the exception's type and message, or the dead-letter reason, cut to 1,024 characters; never a stack trace.

## Reporting progress

Message handlers and jobs report progress through the same method, `IHandlerContext.ReportProgressAsync`, which `IMessageContext` and `IJobContext` inherit:

```csharp
public class ImportCatalogHandler(ICatalog catalog) : IMessageHandler<ImportCatalog>
{
    public async Task HandleAsync(ImportCatalog message, IMessageContext context, CancellationToken ct)
    {
        var pages = await catalog.GetPagesAsync(message.Url, ct);
        for (int i = 0; i < pages.Count; i++)
        {
            await catalog.ImportAsync(pages[i], ct);
            await context.ReportProgressAsync((i + 1) * 100 / pages.Count, $"Page {i + 1} of {pages.Count}", ct);
        }
    }
}
```

- Percent is 0 to 100; anything else throws `ArgumentOutOfRangeException`. Pass null to keep the previous value, for example to change only the message.
- Reporting makes the work show as active at once, even below `ActiveThreshold`, and keeps it in recent work when it finishes.
- It is cheap to call in a loop: the monitor always sees the latest values, and the rest is throttled to about four times a second.
- For a message, a report also adds a `progress` event to the handler's trace span and logs at Debug. It never calls the transport: the message's lease is renewed automatically either way. For a job, it is also saved to the job, where `IJobClient.GetAsync` reads it. See [messages](./messaging#reporting-progress) and [jobs](./durable-jobs#reporting-progress).

## Reading the monitor

Inject `IWorkMonitor` (namespace `Foundatio.Monitoring`), for example in a minimal API endpoint:

```csharp
app.MapGet("/monitor", (IWorkMonitor monitor, CancellationToken cancellationToken) =>
    monitor.GetOverviewAsync(cancellationToken: cancellationToken));

app.MapGet("/monitor/jobs", (IWorkMonitor monitor, CancellationToken cancellationToken) =>
    monitor.GetActiveAsync(new WorkFilter { Kind = WorkKind.Job }, cancellationToken));
```

| Method | Returns |
|---|---|
| `GetOverviewAsync(filter)` | Everything below in one `WorkOverview`, reading each snapshot once |
| `GetInstancesAsync()` | `WorkInstance`: id, service, machine, process id, start and update times, the sources it receives from and the jobs it runs. `IsCurrent` marks the process reading the monitor |
| `GetActiveAsync(filter)` | `ActiveWork`, oldest first, with the instance running it |
| `GetRecentAsync(filter)` | `CompletedWork`, newest first, with its outcome, duration and error |
| `GetStatsAsync(filter)` | `WorkStats` summed across instances: counts and in-flight work added, average durations weighted by how many runs each instance timed, and the longest duration of any instance |
| `GetBacklogAsync()` | `MessageSourceStats` for every queue and durable subscription the instances receive from |
| `GetJobCountsAsync()` | `JobCounts`: how many jobs of each name the instances run are queued, running, succeeded, failed and cancelled |

`WorkFilter` narrows active work, recent work and stats by `Kind`, `Name` (the message type or job name) and `InstanceId`.

- The process reading the monitor uses its live data. Another instance's data is as old as its last snapshot, up to `SnapshotInterval`.
- Times come from each instance's clock, so compare them with care across machines.
- Backlog and job counts are read from this process's transport and job store, once per source and job name, and cached for `SnapshotInterval`, however many dashboards poll. A source the transport cannot count, or whose count failed (logged as a warning), has null counts; a job name whose counts failed has null counts too.
- To count one source yourself, call `IMessageAdmin.GetStatsAsync(source)`.

## Backlog counts

Each count of a `MessageSourceStats` is approximate, may lag sends and settlements by a few seconds, and is null when the transport cannot tell:

| Count | Meaning |
|---|---|
| `Queued` | Waiting to be delivered now: not delayed and not leased to a receiver. Where `InFlight` is null, it also counts delivered messages until they are settled |
| `Delayed` | Waiting for a delivery time in the future, including retries waiting out their delay |
| `InFlight` | Delivered to a receiver and not yet completed, abandoned or dead-lettered |
| `DeadLettered` | In the source's dead-letter queue |
| `OldestQueuedAt` | Since when the longest-waiting queued message has been ready to deliver, by the broker's clock: since it was sent, or since its delay, retry delay or lapsed lease ended. Null when none is queued or the transport cannot tell; a transport that can declares `TransportCapabilities.ReportsOldestQueuedAt` |

Instance subscriptions are not counted. A broker that cannot tell two states apart counts a message in the nearest one it can report. What the counts rest on depends on the broker:

| Transport | Where the counts come from |
|---|---|
| In-memory | Exact counts of the process's own queues and subscriptions. `OldestQueuedAt` is when the oldest queued message became ready: sent, or its delay, retry delay or lapsed lease ended. |
| Redis | The source's stream and consumer group, its lease, retry and delay sets, and its dead-letter stream, read in one script, so the four counts are exact at the moment of the call. Messages held behind an unsettled message of their ordered group count as queued. `OldestQueuedAt` is when the oldest queued message became ready, by the Redis server's clock: added to the stream, its delay or retry delay passed, or its lease lapsed; messages held behind their group are not looked at. |
| SQS | The queue's approximate message attributes (visible, delayed and not visible) and its dead-letter queue's. A retry waiting out its visibility timeout, and a send longer than 15 minutes that the transport holds, are not visible, so they count as in flight. FIFO queues never delay a message, so `Delayed` is null there. AWS documents the attributes as approximate; they can lag by about a minute. `OldestQueuedAt` is null: SQS reports the age of the oldest message only as the CloudWatch metric `ApproximateAgeOfOldestMessage`. |
| Azure Service Bus | The queue's or subscription's runtime properties. Service Bus counts locked messages as active, so messages being handled count as queued and `InFlight` is null. `Delayed` counts a queue's scheduled messages (delayed sends and retries); it is null for subscriptions, whose scheduled messages wait in the topic. The emulator reports no counts, so on it the transport returns null. `OldestQueuedAt` is null. |
| Kafka | Consumer group lag, read without joining the group: the records after the group's committed offsets on the source's topic (and a subscription's own topic). A received message counts as queued until its offset is committed, about a second after it is settled. `InFlight` and `Delayed` are null: receivers' holdings aren't visible across processes, and delayed messages wait in delay topics that all sources share. `DeadLettered` counts the dead letters not yet replayed. `OldestQueuedAt` is null. |
| RabbitMQ | Passive declares of the source's queue and its dead-letter queue: their ready messages, current at the moment of the call. AMQP does not report unacknowledged messages, so `InFlight` is null and a received message that is not settled is counted nowhere, unless `ManagementEndpoint` is set: the management API then counts them as in flight, prefetched deliveries included, lagging by up to its statistics interval (5 seconds), while `Queued` and `DeadLettered` stay current. `Delayed` is null: delayed messages wait in delay queues that all sources share. `OldestQueuedAt` is null: quorum queues do not report their head message's age. |
| Azure Storage Queues | The approximate message counts Storage keeps for the queue and its dead-letter queue. Storage counts invisible messages too, so `Queued` includes messages being handled and delayed ones, and `InFlight` and `Delayed` are null. `OldestQueuedAt` is null: Storage records only when a message was first sent, not when its delay or retry delay ended. |

## Tracing and metrics

Messages and durable jobs emit OpenTelemetry spans and metrics from the `Foundatio` activity source and meter, following the [messaging semantic conventions](https://opentelemetry.io/docs/specs/semconv/messaging/) where one applies. Attributes without a convention are prefixed `foundatio.`.

```csharp
builder.Services.AddOpenTelemetry()
    .WithTracing(t => t.AddSource(FoundatioDiagnostics.ActivitySource.Name))
    .WithMetrics(m => m.AddMeter(FoundatioDiagnostics.Meter.Name));
```

With nothing listening, no span is started and no attribute is formatted.

### Spans

| Span | Kind | When |
|---|---|---|
| `send {queue}`, `publish {topic}` | Producer | One per destination of each `SendAsync`, `PublishAsync` or batch call. |
| `process {queue or topic}` | Consumer | One per delivery a handler runs for, in the trace the message was sent in. |
| `job {name}` | Consumer | One per durable job run, in the trace it was enqueued in. |

| Attribute | On | Value |
|---|---|---|
| `messaging.system` | send, process | The transport: `kafka`, `rabbitmq`, `aws_sqs`, `servicebus`, `redis`, `inmemory`, or another transport's class name without `MessageTransport`, lowercased. |
| `messaging.operation.type` | send, process | `send` or `process`. |
| `messaging.operation.name` | send, process | `send`, `publish` or `process`. |
| `messaging.destination.name` | send, process | The queue or topic name. |
| `messaging.destination.subscription.name`, `messaging.consumer.group.name` | process | The durable subscription's name (usually the service name). |
| `messaging.message.id` | send (one message), process | The message id. |
| `messaging.batch.message_count` | send (a batch) | How many messages the span sent. |
| `messaging.message.conversation_id` | send, process, job | The correlation id, when there is one. |
| `foundatio.message.type` | send (one message), process | The message type's wire name. |
| `foundatio.source.kind` | process | `queue`, `subscription` or `instance`. |
| `foundatio.job.id`, `foundatio.job.name` | job | The job's id and name. |
| `error.type` | all | The exception's full type name, when the send, handler or job failed. The span's status is then `Error`, with an exception event. |

Handlers' and jobs' progress reports add `progress` events to their span.

### Database polls in traces

The outbox dispatcher, the SQL Server job store and the SQL Server transport poll the database on a timer, about once a second per process even when idle, and sweep and heartbeat on timers too. With database tracing, such as OpenTelemetry's SqlClient or Npgsql instrumentation, each of those statements is a span of its own. Every one starts with `/* foundatio:background */` (`FoundatioDiagnostics.BackgroundCommandTag`), so the instrumentation's filter can drop them:

```csharp
builder.Services.AddOpenTelemetry().WithTracing(t => t
    .AddSource(FoundatioDiagnostics.ActivitySource.Name)
    .AddSqlClientInstrumentation(o => o.Filter = command => !FoundatioDiagnostics.IsBackgroundCommand(command)));

// The EF outbox on PostgreSQL: Npgsql traces through the context's data source
builder.Services.AddDbContext<AppDbContext>(o => o.UseNpgsql(connectionString, npgsql => npgsql
    .ConfigureDataSource(d => d.ConfigureTracing(t => t.ConfigureCommandFilter(command => !FoundatioDiagnostics.IsBackgroundCommand(command))))));
```

- Only statements that run on a timer are tagged: claims and receives (also when they find work, which then runs in its own `process` or `job` span), retention sweeps, pruning and instance-subscription heartbeats. Sends, job creates, completions, lease renewals and backlog counts are not.
- EF Core's own instrumentation doesn't see them: the outbox runs its statements on the context's connection, not through EF Core queries.
- They are left out of traces, not hidden from the database: Query Store and `sys.dm_exec_query_stats` show them with the comment.

### Metrics

| Instrument | Type | Unit | Attributes |
|---|---|---|---|
| `messaging.client.sent.messages` | counter | `{message}` | `messaging.system`, `messaging.operation.name` (`send`, `publish`), `messaging.destination.name`, `error.type` when the send failed |
| `messaging.process.duration` | histogram | `s` | `messaging.system`, `messaging.operation.name` (`process`), `messaging.destination.name`, `messaging.destination.subscription.name`, `foundatio.source.kind`, `foundatio.message.type`, `foundatio.outcome`, `error.type` when the handler threw |
| `foundatio.messaging.handled` | counter | `{message}` | as `messaging.process.duration` |
| `foundatio.messaging.dead_lettered` | counter | `{message}` | `messaging.system`, `messaging.destination.name`, `messaging.destination.subscription.name`, `foundatio.message.type` |
| `foundatio.messaging.unmatched` | counter | `{message}` | as `dead_lettered`; messages no handler here takes |
| `foundatio.messaging.discarded` | counter | `{message}` | as `dead_lettered`; messages whose time to live passed |
| `foundatio.messaging.source.messages` | gauge | `{message}` | `messaging.system`, `messaging.destination.name`, `messaging.destination.subscription.name`, `foundatio.source.kind`, `foundatio.message.state` (`queued`, `delayed`, `in_flight`, `dead_lettered`); only with `AddBacklogMetrics`, see [Scaling on the backlog](#scaling-on-the-backlog) |
| `foundatio.messaging.source.processing` | gauge | `{message}` | `messaging.system`, `messaging.destination.name`, `messaging.destination.subscription.name`, `foundatio.source.kind`, `foundatio.message.state` (`active`, `held`, `buffered`); what this process holds unsettled of each source it receives from, in every process with handlers, without `AddBacklogMetrics`. Sum it across processes; see [Scaling on the backlog](#scaling-on-the-backlog) |
| `foundatio.messaging.source.oldest_age` | gauge | `s` | as `source.messages`, without `foundatio.message.state`; only on in-memory, Redis and SQL Server, which date their queued messages, where it is 0 when nothing is queued. Never reported on the other transports, rather than 0 |
| `foundatio.jobs.count` | gauge | `{job}` | `foundatio.job.name`, `foundatio.job.state` (`queued`, `running`, `failed`); only with the jobs builder's `AddBacklogMetrics`, see [Scaling on the backlog](#scaling-on-the-backlog) |
| `foundatio.messaging.outbox.messages` | gauge | `{message}` | `foundatio.message.state` (`pending`, `parked`); with `AddBacklogMetrics` and a [transactional outbox](./outbox) |
| `foundatio.messaging.outbox.oldest_age` | gauge | `s` | how long the oldest pending outbox message has waited; 0 when none is pending |
| `foundatio.jobs.enqueued` | counter | `{job}` | `foundatio.job.name` |
| `foundatio.jobs.completed` | counter | `{run}` | `foundatio.job.name`, `foundatio.outcome` |
| `foundatio.jobs.duration` | histogram | `s` | as `foundatio.jobs.completed` |

`foundatio.outcome` for messages is `success`, `retry`, `dead-lettered`, `lease-lost`, `cancelled`, `settle-failed` or `dead-letter-failed`; for jobs, `succeeded`, `failed`, `cancelled`, `retry`, `released` (stopped by shutdown, to run again) or `lost` (the lease ran out). A subscription's metrics carry its name, so two services' subscriptions to one topic count apart.

## Scaling on the backlog

`AddBacklogMetrics` publishes each source's counts as the gauges above, for dashboards, alerts and autoscalers. It counts the queues and durable subscriptions of the process's handlers, plus any you add, such as a queue of a type the process only sends and never registers a handler for. A process that runs none of the registered handlers, such as the web app of a web and workers split, also counts those [`RunHandlersWhere`](./messaging#choosing-which-handlers-a-process-runs) leaves out, so a deployment scaled to zero is still measured by a process that always runs:

```csharp
builder.Services.AddFoundatioMessaging(m => m
    .UseRedis(connection)
    .MapMessage<GenerateReport>("reports.generate")
    .AddConsumer<SendReceiptHandler>()
    .AddBacklogMetrics(b =>
    {
        b.Interval = TimeSpan.FromSeconds(10);   // how often each source is counted; 15 seconds by default
        b.AddQueue<GenerateReport>();            // handled by the reports deployment, sent from here
        b.AddSubscription<OrderPlaced>("billing");
    }));
```

- Every interval it calls `IMessageAdmin.GetStatsAsync` once per source, and a gauge reports the latest counts when it is observed, so exporting or scraping never waits on the broker. A count that fails is logged as a warning, and that source reports nothing until its next count.
- Every process that adds it reports the same counts of a shared source. Aggregate across processes with `max`, not `sum`.
- Workers that each run a group of handlers don't count the others' sources, which would multiply the same counts, and their broker calls, by every process: on SQS, two `GetQueueAttributes` calls per source per interval, so 5 processes counting 30 queues every 15 seconds make about 1.7 million calls a day. When every process runs some handlers, set `b.CountLeftOut = true` in one that always runs, so the sources of workers scaled to zero are still counted; `false` turns the left-out sources off in a process that runs none.
- Which counts a transport reports is in [Backlog counts](#backlog-counts). Scale on `queued` plus `in_flight` where the transport counts it separately: take `max` within each state to remove the duplicate reports, then `sum` the states. On RabbitMQ, `in_flight` includes prefetched deliveries. On SQS, `in_flight` also counts retries and delays waiting to become visible, so scale on `queued` plus what the workers [are handling](#what-each-process-is-handling) instead.
- The `oldest_age` gauge is how long the oldest queued message has been ready: a retry or a delayed message counts from when its delay ended, so one message that keeps failing doesn't make the queue look behind. Only in-memory, Redis and SQL Server report it (0 when the source is empty). On the other transports the series is absent, never 0, so a latency alert or scaler on it must treat no data as unknown, not as healthy.

With the OpenTelemetry Prometheus exporter, the gauges are `foundatio_messaging_source_messages`, `foundatio_messaging_source_oldest_age_seconds` and `foundatio_messaging_source_processing`. A [KEDA](https://keda.sh) `ScaledObject` that scales a reports worker on its queue:

```yaml
apiVersion: keda.sh/v1alpha1
kind: ScaledObject
metadata:
  name: reports-worker
spec:
  scaleTargetRef:
    name: reports-worker
  minReplicaCount: 0
  maxReplicaCount: 10
  triggers:
    - type: prometheus
      metadata:
        serverAddress: http://prometheus.monitoring:9090
        query: sum(max by (foundatio_message_state) (foundatio_messaging_source_messages{messaging_destination_name="reports.generate",foundatio_message_state=~"queued|in_flight"}))
        threshold: "100"   # messages per replica
```

On Redis, scale on latency instead with `max(foundatio_messaging_source_oldest_age_seconds{messaging_destination_name="reports.generate"})` and a threshold in seconds. On AWS, export the same gauges with OTLP (for example through the ADOT collector, which writes them to CloudWatch as EMF), and scale the ECS service with target tracking on a metric math expression that takes each state's `max` across tasks, adds the states, and divides by the service's running task count (SQS's own `ApproximateAgeOfOldestMessage` metric is its latency signal); target tracking cannot scale up from zero, so add a step-scaling alarm on the same metric for that. Scaling from zero needs a process that is always running, such as the web app that sends the work, to add the queue.

Durable jobs have the same opt-in gauge, `foundatio.jobs.count`, from the jobs builder's `AddBacklogMetrics`. It counts every job name the process runs, the jobs its CRON schedules enqueue, and any you add, plus, in a process that runs none of the registered jobs (or with `b.CountLeftOut = true`), the jobs and schedules [`RunJobsWhere`](./durable-jobs#choosing-which-jobs-and-schedules-a-process-runs) leaves out:

```csharp
builder.Services.AddFoundatioJobs(j => j
    .UseRedis()
    .AddJob<GenerateReportJob>()
    .AddBacklogMetrics(b =>
    {
        b.Interval = TimeSpan.FromSeconds(10);   // 15 seconds by default
        b.AddJob<ExportArgs>();                  // enqueued here, run by the exports deployment
        b.AddJob("billing.close-month");         // by job name
    }));
```

- Every interval it calls the store's `CountAsync` three times per job name (one sorted-set length each on Redis). `queued` includes jobs waiting for a delay or a retry; `failed` counts the failed jobs the store keeps (`RetainFailedFor`, 7 days by default), so alert on its increase. As for messages, take `max` across processes within each state, then `sum` the states.
- With Prometheus it is `foundatio_jobs_count`; scale a reports worker with `sum(max by (foundatio_job_state) (foundatio_jobs_count{foundatio_job_name="MyApp.Reports.GenerateReport",foundatio_job_state=~"queued|running"}))`. There is no job age gauge yet.

### What each process is handling

A broker's in-flight count can't tell a busy worker from an idle one. On SQS, `in_flight` is every hidden message: those whose handlers run, those received ahead of a free handler, retries waiting out their visibility timeout and delayed messages hidden until due. One message retried in 30 minutes then keeps a scaled-to-zero worker at one replica for 30 minutes, while scaling on `queued` alone would scale away a worker in the middle of a long handler. Each process knows the difference, and reports it in the `foundatio.messaging.source.processing` gauge, per source, without `AddBacklogMetrics`:

- `active`: a handler is running or settling the message.
- `buffered`: received ahead of a free handler slot, waiting for one (see [Handling outcomes](./messaging#handling-outcomes)).
- `held`: waiting in-process out a retry delay the broker can't apply. Rare on SQS, which delays retries with its visibility timeout (they count in neither state); common on Kafka and RabbitMQ without delayed delivery.

Unlike the broker's counts, each process reports only its own messages: `sum` it across processes. Scale on the queued messages plus those the workers are working on, `max` of `queued` (reported by every process that counts the queue) plus the `sum` of `active` and `buffered`:

```yaml
  triggers:
    - type: prometheus
      metadata:
        serverAddress: http://prometheus.monitoring:9090
        query: |
          max(foundatio_messaging_source_messages{messaging_destination_name="reports.generate",foundatio_message_state="queued"})
          + (sum(foundatio_messaging_source_processing{messaging_destination_name="reports.generate",foundatio_message_state=~"active|buffered"}) or vector(0))
        threshold: "16"   # the worker's MaxConcurrency: messages per replica
```

The `or vector(0)` keeps the query defined when no worker runs. SQS's own counts can also drive the `queued` half: KEDA's `aws-sqs-queue` scaler with `scaleOnInFlight: "false"` reads `ApproximateNumberOfMessagesVisible` itself, and a second, `prometheus`, trigger on the `sum` of `active` and `buffered` keeps the workers that are busy; KEDA scales to the larger of the two. That leaves out a retry waiting out its delay until it is visible again, when it counts as queued and scales a worker back up. Use the queue's physical name, which the [SQS transport](./implementations/aws#messages-and-events) derives from the Foundatio name.

## Cost

- **Per message or job**: following one costs about 90 nanoseconds and allocates nothing: a few interlocked updates and two uncontended locks. The tracking fields live in the handler's context, which is allocated anyway; it grew by about 64 bytes. On the in-memory transport with a no-op handler, throughput with tracking was within measurement noise of throughput without it.
- **Per snapshot**: building one takes a pass over the active work, the counters and the recent buffer. Writing it is one `SetAsync` and one `ListAddAsync` per interval per instance, and at most one more a second while work shows as active, finishes visibly or reports progress. With 20 message types, a snapshot is about 6 KB; a recent buffer full of 100 failures with 200-character errors adds about 60 KB, and errors at the 1,024-character cap about 140 KB.
- **Per read**: one `GetListAsync` and one `GetAllAsync` on the cache. Backlog adds one `GetStatsAsync` per source, and job counts five `CountAsync` calls per job name, at most once per interval.
- **Memory**: the recent buffer, and one counter per message type and source or job name with a bucket per minute of the window. Beyond 2,048 counters, more names are counted together as `(other)`, so a flood of unknown message types cannot grow memory without bound.
