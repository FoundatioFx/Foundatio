# Distributed Tracing

Foundatio carries [W3C trace context](https://www.w3.org/TR/trace-context/) through the message bus, queues and jobs, so a trace that starts in one service continues in the code that handles the message, even when that code runs in a different process or is written with a different library.

It uses `System.Diagnostics.Activity`, so it works with OpenTelemetry, Application Insights and any other tool that listens to an `ActivitySource`.

## What Foundatio Does

### On publish and enqueue

When you call `PublishAsync` or `EnqueueAsync`, Foundatio:

1. Starts a `Publish` or `Enqueue` activity of kind `Producer` (only when a listener is attached).
2. Writes the standard trace context keys into the message properties, using `DistributedContextPropagator.Current`:
   - `traceparent`
   - `tracestate`, when the current activity has one
   - `baggage`, when the current activity has baggage items
3. Sets `CorrelationId` to the trace id (32 lowercase hex characters) when you did not set one.

Keys you or the transport SDK already set are never overwritten. A `CorrelationId` you set is never changed, and the trace context is still written.

```csharp
using var activity = activitySource.StartActivity("Checkout");

await messageBus.PublishAsync(new OrderCreated { OrderId = 123 });

// The message has:
// - CorrelationId = activity.TraceId (for example "0af7651916cd43dd8448eb211c80319c")
// - Properties["traceparent"] = the Publish span's W3C traceparent
```

Nothing is written when there is no current activity, or when it does not use the W3C id format.

### On handle and process

When a subscriber or queue job receives a message, Foundatio starts a `HandleMessage` or `ProcessQueueEntry` activity of kind `Consumer`. The parent context is found like this, first match wins:

1. The `traceparent` property. The key is matched case-insensitively, an exact-case match wins, and otherwise the last value wins. `tracestate` and `baggage` are restored on the new activity.
2. The `CorrelationId`, when it holds a W3C traceparent string. This is how messages from earlier Foundatio versions, and from producers that only send a correlation header, are continued. It is a legacy path that will be removed in v14.
3. Nothing. The activity starts in the current trace, or in a new trace when there is none.

An invalid value (uppercase hex, all zeros, garbage) is ignored with a debug log that does not include the value. It never throws.

The parent is parsed as a remote parent, so `ParentBased` samplers follow the producer's sampled flag, including for `-00`.

The `traceparent`, `tracestate` and `baggage` properties are not copied into activity tags, because baggage can carry sensitive values.

## Parent and Link

The OpenTelemetry messaging conventions recommend that a process span links to the context of the message it processes, and allow it to also be a child of that context. Foundatio does both by default.

| `TraceContextMode` | Parent | Links | When to use it |
|---|---|---|---|
| `ParentAndLink` (default) | The producer's context | The producer's context, plus the activity that was current when processing started | One connected trace from the producer's request to the handler |
| `LinkOnly` | The activity that is current when processing starts, or none | The producer's context | Heavy fan-out, or queues with long delays, where one trace would grow too wide or too long |

Set it on the message bus options. Queue jobs and work item jobs override a `protected virtual TraceContextMode TraceContextMode` property.

```csharp
var messageBus = new InMemoryMessageBus(o => o.TraceContextMode(TraceContextMode.LinkOnly));

public class OrderEmailJob : QueueJobBase<OrderEmail>
{
    public OrderEmailJob(IQueue<OrderEmail> queue) : base(queue) { }

    protected override TraceContextMode TraceContextMode => TraceContextMode.LinkOnly;
}
```

## Spans and Tags

| Activity | Kind | Operation name | Display name |
|---|---|---|---|
| Publish | Producer | `Publish` | `Publish: {MessageType}` |
| Enqueue | Producer | `Enqueue` | `Enqueue: {QueueName}` |
| Handle a message | Consumer | `HandleMessage` | `Message: {MessageType}` |
| Process a queue entry or work item | Consumer | `ProcessQueueEntry` | `Queue: {EntryType}` or `Work Item: {Name}` |

They carry these tags, following the [OpenTelemetry messaging conventions](https://opentelemetry.io/docs/specs/semconv/messaging/messaging-spans/):

| Tag | Value |
|---|---|
| `messaging.system.name` | `foundatio` for the in-memory implementations, or the provider's system such as `kafka` or `rabbitmq` |
| `messaging.operation.type` | `send` for publish and enqueue, `process` for handle and process |
| `messaging.operation.name` | `publish`, `enqueue` or `process` |
| `messaging.destination.name` | The topic or queue name |
| `messaging.message.id` | The unique id or queue entry id |
| `messaging.message.conversation_id` | The `CorrelationId` |

The tags Foundatio used before (`MessageType`, `CorrelationId`, `QueueName` and message properties) are still added. Span names are unchanged for now, so existing dashboards keep working.

## OpenTelemetry Setup

```csharp
services.AddOpenTelemetry()
    .WithTracing(builder =>
    {
        builder.AddSource(FoundatioDiagnostics.ActivitySource.Name);
    });
```

If you use a custom `DistributedContextPropagator.Current`, Foundatio uses it for both writing and reading. On .NET 10 and later the default is the W3C propagator.

## Sending Trace Context From Other Systems

A producer that is not using Foundatio should send the W3C keys as message properties or headers (Kafka headers, RabbitMQ headers, SQS message attributes, Service Bus application properties):

| Key | Example |
|---|---|
| `traceparent` | `00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01` |
| `tracestate` | `vendor=value` (optional) |
| `baggage` | `tenant=a` (optional) |

The names are matched case-insensitively. Use lowercase, which is what the specification and most libraries use. A producer that can only send a correlation header can put the full `traceparent` string in `CorrelationId`, which is read as a fallback.

## Limitations

- **Baggage** means `Activity` baggage, which is what `DistributedContextPropagator` reads and writes. OpenTelemetry's `Baggage.Current` is a separate API and is not propagated by Foundatio.
- **Amazon SQS and SNS** allow ten message attributes. The trace keys use the slots your own properties leave free, and are dropped in the order `baggage`, `tracestate`, `traceparent` when they do not fit. Message sending never fails because of them.
- **Azure Service Bus** also writes its own `Diagnostic-Id` property. It is used as a fallback parent when there is no `traceparent`.
- **RabbitMQ.Client** writes `traceparent` itself when something listens to its `RabbitMQ.Client.Publisher` source. Foundatio reads the same keys either way.
- **Azure Storage queues in legacy mode** do not carry message properties, so they carry no trace context.

## Migrating From Earlier Versions

- `CorrelationId` now defaults to the trace id instead of `Activity.Id`.
- The `TraceState` property is no longer written. `tracestate` replaces it, and a `TraceState` key on an incoming message is still read, because keys are matched case-insensitively.
- Message properties seen by subscribers now include `traceparent` and, when present, `tracestate` and `baggage`.
- During a rolling deploy, a consumer still on an older version cannot parse the new `CorrelationId` and starts a new root trace. It does not throw.

## Next Steps

- [Messaging](/guide/messaging) - Pub/sub patterns
- [Queues](/guide/queues) - Queue options and behaviors
- [Jobs](/guide/jobs) - Queue processor jobs
