# Distributed Tracing

Foundatio carries [W3C trace context](https://www.w3.org/TR/trace-context/) through the message bus, queues and queue jobs, so a trace that starts in one service continues in the code that handles the message, even when that code runs in a different process or is written with a different library.

It uses `System.Diagnostics.Activity`, so it works with OpenTelemetry, Application Insights and any other tool that listens to an `ActivitySource`. All Foundatio activities come from one source, `FoundatioDiagnostics.ActivitySource`, named `Foundatio`.

## OpenTelemetry Setup

```csharp
services.AddOpenTelemetry()
    .WithTracing(builder =>
    {
        builder.AddSource(FoundatioDiagnostics.ActivitySource.Name);
    });
```

Without a listener on the `Foundatio` source no Foundatio activities are created. Trace context is still written to messages when your own code has a current activity.

## What Foundatio Does

### On publish and enqueue

When you call `PublishAsync` or `EnqueueAsync`, Foundatio:

1. Starts a `Publish` or `Enqueue` activity of kind `Producer`, when a listener samples it. It becomes `Activity.Current` for the rest of the steps.
2. Sets `CorrelationId` to `Activity.Current.Id` when you did not set one. For a W3C activity that is the same string as `traceparent`.
3. Writes the trace context of `Activity.Current` into the message properties through `DistributedContextPropagator.Current`. With the default propagator the keys are:
   - `traceparent`
   - `tracestate`, when the activity has one
   - `baggage`, when the activity has baggage items

```csharp
using var activity = activitySource.StartActivity("Checkout");

await messageBus.PublishAsync(new OrderCreated { OrderId = 123 });

// With a listener on the Foundatio source, the message has:
// - Properties["traceparent"] = the Publish span's id, which is in the Checkout trace
// - CorrelationId = the same value
//
// Without one, both hold the Checkout activity's id.
```

What you set yourself is kept:

- A `CorrelationId` you set is never changed, and the trace context is still written.
- A key that is already in the properties, in any casing, is never overwritten.
- If you set `traceparent` yourself, `tracestate` is not written either, because the two describe one trace. `baggage` is still added when it is absent. Consumers then continue from the `traceparent` you set, not from the `Publish` or `Enqueue` activity.

Nothing is written, and `CorrelationId` stays empty, when there is no current activity and no listener samples the `Publish` or `Enqueue` activity. When the current activity does not use the W3C id format, `CorrelationId` is its hierarchical id and no trace properties are written.

::: warning Trace volume
With a sampling listener, a publish or enqueue made outside any activity starts a new root trace, unless you passed a trace in the message (see below). That includes the messages Foundatio sends itself, such as cache invalidation from `HybridCacheClient` and lock release notifications from `CacheLockProvider`.
:::

If nothing is current but you passed a trace in the message (a `traceparent` property, or a `CorrelationId` that is a W3C traceparent), the `Publish` or `Enqueue` activity joins that trace instead of starting a new one. For a hierarchical `CorrelationId` (it starts with `|`) no producer activity is started, so the id reaches the consumer unchanged.

### On handle and process

When a message bus subscriber, a [queue job](./jobs#queue-processor-jobs) or a [work item job](./jobs#work-item-jobs) receives a message, Foundatio starts a `HandleMessage` or `ProcessQueueEntry` activity of kind `Consumer`. The parent is found like this, first match wins:

1. The `traceparent` property. The key is matched case-insensitively, an exact-case match wins, and otherwise the last value wins. `tracestate` is read the same way.
2. The `CorrelationId`, when it holds a W3C traceparent string. This continues messages from Foundatio 13.0 and earlier, and from producers that only send a correlation header.
3. The `CorrelationId`, when it is a hierarchical activity id (it starts with `|`).
4. Nothing. The activity is a child of the activity that is current when processing starts, or a new root when there is none. Any other `CorrelationId` is treated as a business value and is never used as a parent.

For the first two, the consumer activity is a child of the producer's context and also [links](https://opentelemetry.io/docs/concepts/signals/traces/#span-links) to it, as the OpenTelemetry messaging conventions recommend. If another W3C activity is current when processing starts, such as a queue job's `DequeueQueueEntry` activity, it is linked as well. `tracestate` is restored on the activity, and baggage is read through `DistributedContextPropagator.Current` and added to it.

An invalid `traceparent` (uppercase hex, all zeros, garbage) is ignored together with its `tracestate`, with a debug log that does not include the value. It never throws.

A parent from the first two is parsed as a remote parent, so `Activity.HasRemoteParent` is `true` and samplers that treat remote and local parents differently, such as OpenTelemetry's `ParentBasedSampler`, apply their remote-parent rules to the producer's sampled flag.

The `traceparent`, `tracestate`, `baggage` and `Correlation-Context` properties are not copied into activity tags, because baggage can carry sensitive values. Other message properties are.

The `CorrelationId` is added to the logging scope of the handler whether or not a listener is attached.

## Spans and Tags

| Activity | Kind | Operation name | Display name |
|---|---|---|---|
| Publish | Producer | `Publish` | `Publish: {MessageType}` |
| Enqueue | Producer | `Enqueue` | `Enqueue: {QueueName}` |
| Handle a message | Consumer | `HandleMessage` | `Message: {MessageType}` |
| Process a queue entry | Consumer | `ProcessQueueEntry` | `Queue: {EntryType}` |
| Process a work item | Consumer | `ProcessQueueEntry` | `Work Item: {Name}` |

They carry these tags:

| Tag | Value |
|---|---|
| `messaging.system.name` | `foundatio`, unless the provider reports its own system such as `kafka` or `rabbitmq` |
| `messaging.operation.type` | `send` for publish and enqueue, `process` for handle and process |
| `messaging.operation.name` | `publish`, `enqueue` or `process` |
| `messaging.destination.name` | The message bus topic or the queue name |
| `messaging.message.id` | The message's `UniqueId` when it has one, or the queue entry id |

The tag names follow the [OpenTelemetry messaging conventions](https://opentelemetry.io/docs/specs/semconv/messaging/messaging-spans/) version 1.46. Those conventions are in Development status, so the names can change in a later Foundatio release.

The tags Foundatio used before (such as `MessageType`, `CorrelationId`, `QueueName`, `EntryType` and the message properties) are still added, and the operation and display names are unchanged, so existing dashboards keep working. When publishing, enqueueing or a handler throws, the activity's status is set to `Error` and the exception is recorded on it.

## Sending Trace Context From Other Systems

A producer that is not using Foundatio should send the W3C keys as message properties or headers (Kafka headers, RabbitMQ headers, SQS message attributes, Service Bus application properties):

| Key | Example |
|---|---|
| `traceparent` | `00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01` |
| `tracestate` | `vendor=value` (optional) |
| `baggage` | `tenant=a` (optional) |

The names are matched case-insensitively. Use lowercase, which is what the specification and most libraries use. A producer that can only send a correlation header can put the full `traceparent` string in `CorrelationId`, which is read as a fallback.

## Queue Handlers Without a Job

Only message bus subscribers, `QueueJobBase<T>` and `WorkItemJob` start a consumer activity. A handler passed to `IQueue<T>.StartWorkingAsync`, and code that calls `DequeueAsync` itself, gets none. The entry still carries the trace context in `Properties`, so you can start the activity yourself:

```csharp
var entry = await queue.DequeueAsync();
if (entry is null)
    return;

entry.Properties.TryGetValue("traceparent", out string? traceParent);
entry.Properties.TryGetValue("tracestate", out string? traceState);

using var activity = ActivityContext.TryParse(traceParent, traceState, isRemote: true, out var parent)
    ? activitySource.StartActivity("ProcessOrder", ActivityKind.Consumer, parent)
    : activitySource.StartActivity("ProcessOrder", ActivityKind.Consumer);

// process the entry, then
await entry.CompleteAsync();
```

## Limitations

- **Custom propagators.** A custom `DistributedContextPropagator.Current` is used to write the properties and to read baggage. The parent is always read from the `traceparent` and `tracestate` properties (or `CorrelationId`), so a propagator that writes other key names is not continued by Foundatio consumers.
- **Baggage** means `Activity` baggage, which is what `DistributedContextPropagator` reads and writes. OpenTelemetry's `Baggage.Current` is a separate API and is not propagated by Foundatio.
- **Transports** differ in how they carry the keys, and some drop them. See [Trace Context](./provider-behavioral-gaps#trace-context) in the provider behavioral gaps.

## Upgrading From 13.0

- Publish and enqueue create `Producer` activities, and `HandleMessage` and `ProcessQueueEntry` change kind from `Internal` to `Consumer` and gain links. Inside a trace, the tree gains one level between your activity and the handler. Outside a trace, see the trace volume note above.
- `CorrelationId` still defaults to `Activity.Current.Id`. With a listener that is now the id of the `Publish` or `Enqueue` activity, in the same trace as before.
- Message properties seen by subscribers and queue handlers now include `traceparent` and, when present, `tracestate` and `baggage`.
- The `TraceState` property is no longer written. `tracestate` replaces it, and a `TraceState` key on an incoming message is still read, because keys are matched case-insensitively.
- During a rolling deploy, a consumer still on 13.0 continues the trace through `CorrelationId` but does not restore `tracestate` or baggage, and copies the new properties, `baggage` included, into its activity tags.
- `PublishAsync` no longer modifies the `MessageOptions` you pass in, so one instance can be reused.

## Next Steps

- [Messaging](/guide/messaging) - Pub/sub patterns
- [Queues](/guide/queues) - Queue options and behaviors
- [Jobs](/guide/jobs) - Queue processor jobs
- [Provider Behavioral Gaps](/guide/provider-behavioral-gaps#trace-context) - How each transport carries trace context
