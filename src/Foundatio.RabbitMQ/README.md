![Foundatio](https://raw.githubusercontent.com/FoundatioFx/Foundatio/master/media/foundatio-dark-bg.svg#gh-dark-mode-only "Foundatio")![Foundatio](https://raw.githubusercontent.com/FoundatioFx/Foundatio/master/media/foundatio.svg#gh-light-mode-only "Foundatio")

[![Build status](https://github.com/FoundatioFx/Foundatio/workflows/Build/badge.svg)](https://github.com/FoundatioFx/Foundatio/actions)
[![NuGet Version](http://img.shields.io/nuget/v/Foundatio.RabbitMQ.svg?style=flat)](https://www.nuget.org/packages/Foundatio.RabbitMQ/)
[![feedz.io](https://img.shields.io/badge/endpoint.svg?url=https%3A%2F%2Ff.feedz.io%2Ffoundatio%2Ffoundatio%2Fshield%2FFoundatio.RabbitMQ%2Flatest)](https://f.feedz.io/foundatio/foundatio/packages/Foundatio.RabbitMQ/latest/download)
[![Discord](https://img.shields.io/discord/715744504891703319)](https://discord.gg/6HxgFCx)

Pluggable foundation blocks for building loosely coupled distributed apps.

## ✨ Why Choose Foundatio?

- 🔌 **Pluggable implementations** - Swap Redis, Azure, AWS, or in-memory with no code changes
- 🧪 **Developer friendly** - In-memory implementations for fast local development and testing
- 💉 **DI native** - Built for Microsoft.Extensions.DependencyInjection
- 🎯 **Interface-first** - Code against abstractions, not implementations
- ⚡ **Production ready** - Battle-tested in high-scale applications
- 🔄 **Consistent APIs** - Same patterns across caching, queues, storage, and more

## 🧱 Core Building Blocks

| Feature | Description |
|---------|-------------|
| [**Caching**](https://foundatio.dev/guide/caching) | In-memory, Redis, and hybrid caching with automatic invalidation |
| [**Queues**](https://foundatio.dev/guide/queues) | Reliable message queuing with Redis, Azure, AWS SQS |
| [**Locks**](https://foundatio.dev/guide/locks) | Distributed locking and throttling |
| [**Message Bus (legacy)**](https://foundatio.dev/guide/message-bus) | `IMessageBus` pub/sub with Redis, AWS SNS/SQS, RabbitMQ, Kafka, Azure Service Bus |
| [**Jobs**](https://foundatio.dev/guide/jobs) | Background job processing with queue integration |
| [**Messaging**](https://foundatio.dev/guide/messaging) | Send commands and publish events to DI handlers, with retries and dead letters |
| [**Durable Jobs**](https://foundatio.dev/guide/durable-jobs) | Tracked background jobs with arguments, progress, cancellation and CRON |
| [**File Storage**](https://foundatio.dev/guide/storage) | Unified file API for disk, S3, Azure Blob, and more |
| [**Resilience**](https://foundatio.dev/guide/resilience) | Retry policies, circuit breakers, and timeouts |

## 🚀 Quick Start

```bash
dotnet add package Foundatio.RabbitMQ
```

```csharp
// Messaging: commands and events between services (see "Message transport (preview)" below)
builder.Services.AddFoundatioMessaging(m => m
    .UseRabbitMQ("amqp://guest:guest@localhost:5672")
    .UseServiceName("orders")
    .AddConsumer<SendReceiptHandler>());
await messages.SendAsync(new SendReceipt(orderId));   // IMessageClient, from DI

// Legacy message bus, for existing code; new code uses the messaging above
IMessageBus messageBus = new RabbitMQMessageBus(o => o.ConnectionString("amqp://localhost"));
```

### Message transport (preview)

`RabbitMQMessageTransport` plugs RabbitMQ 4 into Foundatio's newer messaging (`IMessageClient`, `AddConsumer`, `AddSubscriber`) and supports queues (competing consumers), topics with durable and per-instance subscriptions, dead letters, and durable delays without the archived delayed-message plugin. It has been tested on RabbitMQ 4.2, 4.3 and 4.4.

```csharp
services.AddFoundatioMessaging(m => m
    .UseRabbitMQ(new RabbitMQMessageTransportOptions
    {
        ConnectionString = "amqp://guest:guest@localhost:5672",
        Prefix = "myapp",
        ManagementEndpoint = new Uri("http://localhost:15672"),  // optional: counts in-flight messages, warns about held-up delays
        ConsumerTimeout = TimeSpan.FromHours(4)                  // optional: handlers here may hold a message up to 4 hours (RabbitMQ 4.3+)
    }));
```

- `UseRabbitMQ("amqp://guest:guest@localhost:5672")` uses the default options.
- `UseRabbitMQ()`, or options without a `ConnectionString`, uses the `IConnection` registered in DI (Aspire's `AddRabbitMQClient` registers one), which stays the app's. `UseRabbitMQ(connection, options)` takes one explicitly.
- `UseRabbitMQ(sp => new RabbitMQMessageTransportOptions { ... })` builds the options from the service provider, for example from configuration.
- The service provider creates the transport and disposes it at shutdown. `LoggerFactory` and `TimeProvider` come from DI unless the options set them.

How it maps to RabbitMQ:

- **Queue**: a quorum queue `<prefix>.queue.<name>`. **Topic**: a fanout exchange `<prefix>.topic.<name>`. **Durable subscription**: a quorum queue `<prefix>.subscription.<topic>:<name>` bound to it; a new subscription gets messages published after it is created, and `MessageDestination.Subscription` sends (dead-letter replays) go straight to its queue. **Instance subscription**: an exclusive, auto-deleted classic queue bound to the exchange, which the broker deletes when the receiver closes or its connection is lost, so nothing is left behind by a crashed process.
- **Dead letters**: a quorum queue per source, `<prefix>.deadletter.queue.<name>` or `<prefix>.deadletter.subscription.<topic>:<name>`. Dead-lettering sends a copy with the reason (cut to 4 KiB) and then acknowledges the original; a dead letter released by a peek goes back to its place. AMQP has no way to move a message between queues atomically, and an acknowledgement is not confirmed, so when the channel closes or its node loses the cluster between the copy and the acknowledgement, the original is delivered again, usually dead-lettered again, and the dead-letter queue holds it twice with the same message id (in a 90-second partition, 226 entries for 208 messages). Dead-letter counts are then that much higher, and a replay sends each copy.
- **Sending**: every send and publish waits for publisher confirms, for at most `PublishTimeout` (30 seconds by default), and then fails with a `MessageBusException`: the messages may or may not have been delivered, and the transport drops its publishing connection so the next send connects again. The queue, or the topic's exchange and the subscription's binding, is declared first, so nothing sent before a receiver exists is lost. A send to a queue another process deleted comes back as unroutable, and the transport declares it again and sends once more. A publish to a topic without subscriptions is dropped.
- **Leases**: a delivery stays with its receiver's channel until it is settled, so leases never expire (`LeaseExpiration = false`); renewing reports a delivery whose channel has closed. Unsettled deliveries go back to their queue when the receiver or its connection closes. A receiver whose channel closes, or whose queue is deleted, faults and Foundatio replaces it. RabbitMQ takes back a delivery held longer than `consumer_timeout` (30 minutes by default): RabbitMQ 4.3 cancels the consumer, older brokers close its channel, and either way the message is delivered again and settling the old delivery throws `MessageLeaseLostException`. For handlers that run longer, set `ConsumerTimeout` in the transport's options, which every consumer of that process sends as its `x-consumer-timeout` argument (RabbitMQ 4.3 or later; older brokers ignore it and the transport logs a warning). The broker times a delivery from when it sends it, buffered or not, so with `ConsumerTimeout` set the receiver buffers no deliveries behind busy handler slots, only about a second's worth for fast handlers; and when it fires, the broker returns every unsettled delivery of that consumer, so the handlers running them are cancelled and run again. Alternatively, set a `consumer-timeout` policy on their queues (RabbitMQ 3.12 or later), above twice the longest handler run, since the receiver then buffers as many deliveries as it has handler slots; or use jobs. The transport never sets the timeout as a queue argument: RabbitMQ 4.3 refuses to declare a queue again without the same value, so every process that sends to it would have to agree.
- **Delivery counts and retries**: quorum queues are declared with `x-delivery-limit: -1`, so the broker never dead-letters or drops a message on its own; Foundatio decides. They count a delivery returned by a closed channel, but not one released with a requeue, so an abandoned message is sent to its queue again carrying its delivery count, and the original is then acknowledged. A crash between the two delivers it twice.
- **Delays**: 28 shared levels, `<prefix>.delay.00` to `<prefix>.delay.27`, each a topic exchange and a quorum queue that holds messages for 2^level seconds and then dead-letters them, at least once, to the next level; the routing key spells the delay in binary and ends with the target's name. Delayed sends, publishes and retries wait on the broker, survive restarts with no process running, and arrive within about a second after they are due (delays are whole seconds, rounded up; Foundatio holds retries under a second in-process). A target's delays all pass through its landing queue (below), whose dead-letter worker forwards at most 32 at a time and waits for each to be confirmed, which caps how fast one target's delays arrive; delays to different targets go through different landing queues. Measured on RabbitMQ 4.4 on 4 CPUs, one queue's landing queue passed on about 7,400 to 8,100 a second: 10,000 one-second delays to it, sent at about 11,500 a second, arrived 140 to 200 ms late at the median and 310 to 450 ms at the 99th percentile, against 5 to 40 and 30 to 100 ms without a landing queue, and 30,000 sent at about 7,000 a second arrived up to 760 ms late, against 440 ms. The longest delay is 2^28 - 1 seconds, about 8.5 years. A delay enters at the level of its highest set bit, so a short delay costs about what an immediate send does. `DelayedDelivery = false` declares none of this: Foundatio then holds retries in-process and rejects delayed sends.
- **Landing queues**: from the last level, `<prefix>.delay` routes a due message by its target's name to the target's landing queue, `<prefix>.landing.queue.<name>`, `<prefix>.landing.subscription.<topic>:<name>` or `<prefix>.landing.topic.<name>`, or for a dead-letter queue that a delayed abandon of a dead letter sends back to, `<prefix>.landing.deadletter.queue.<name>` or `<prefix>.landing.deadletter.subscription.<topic>:<name>`: a quorum queue with `x-message-ttl: 0` that dead-letters each message, at least once, through `<prefix>.delay.final`, where every queue and topic is bound by its name, into its target. It is declared before the target's first delayed message (one more quorum queue per queue, subscription or topic that ever gets one) and deleted with its queue by `DeleteAsync`, also from a transport with `DelayedDelivery = false`; a topic's stays, like its exchange. A first delayed send to a queue while another process deletes it can declare the landing queue again just after the delete: it then stays, an idle quorum queue, until the queue is deleted again or an operator deletes it. A target without one goes straight on: `<prefix>.delay.final` is the alternate exchange of `<prefix>.delay`. Instance subscriptions never get one, since it would outlive them. A landing queue an operator deletes is declared again with its target's next delayed message by another process, after a restart, or when the transport declares its topology again after finding part of it missing; until then the target's delays go straight on. A delayed message for a queue that was deleted, or a topic without subscriptions, goes to `<prefix>.discard`, a queue that keeps nothing.
  - **Upgrading from an earlier preview**: a broker that ran a preview from before landing queues with the same `Prefix` refuses the new `<prefix>.delay`, whose alternate exchange changed, so every send and receive fails with a `MessageBusException` saying so. Every queue and topic is bound to that exchange by its name. Deleting it alone drops the delayed messages already waiting for targets the new version has not used yet, which go to `<prefix>.discard`. With the earlier preview's processes stopped, and after the new version has reported the error (it declares `<prefix>.delay.final` first):
    1. Copy each binding of `<prefix>.delay` to `<prefix>.delay.final`, with the same destination and routing key.
    2. Delete `<prefix>.delay`.
    3. Restart the new version right away. It declares `<prefix>.delay` again, and binds the last delay level to it, on its first send or receive; a delayed message that comes due before then waits for the broker to try it again (`dead_letter_worker_publisher_confirm_timeout`, 3 minutes), and 32 of them hold up the level meanwhile.

    With the management API, `curl` and `jq` (set `PREFIX`, and the API's URI, virtual host and credentials):

    ```bash
    set -euo pipefail
    PREFIX=myapp API=http://localhost:15672/api VHOST=%2F AUTH=guest:guest

    curl -sfu "$AUTH" "$API/exchanges/$VHOST/$PREFIX.delay/bindings/source" \
      | jq -r '.[] | "\(.destination_type[0:1]) \(.destination) \(.routing_key)"' \
      | while read -r type destination key; do
          curl -sfu "$AUTH" -X POST -H 'content-type: application/json' -d "{\"routing_key\": \"$key\"}" \
            "$API/bindings/$VHOST/e/$PREFIX.delay.final/$type/$destination"
        done
    curl -sfu "$AUTH" -X DELETE "$API/exchanges/$VHOST/$PREFIX.delay"
    ```

    Measured on RabbitMQ 4.4, with 20 forty-second delays waiting for each of two queues and a topic: after these steps all 60 arrived within 0.1 s of being due, though the new version used only one of the queues until then; none went to `<prefix>.discard`, and no level held up expired messages. Choosing another `Prefix` instead strands everything queued or delayed under the old one.
- **Targets that refuse delayed messages**: the broker's dead-letter worker for a queue forwards at most `dead_letter_worker_consumer_prefetch` (32) of its expired messages at a time and waits for the next hop to confirm each one; a message the next hop refuses stays pending until `dead_letter_worker_publisher_confirm_timeout` (3 minutes) has passed. A target refuses when it is full under a `max-length` or `max-length-bytes` with `overflow: reject-publish`, and a quorum queue without a majority confirms nothing. Only its landing queue meets the target, so a refusing queue or subscription holds up only its own delayed messages and retries, and a subscription also its topic's delayed publishes; other targets' delays arrive on time. Its own delays resume 3 to 6 minutes after it has room again, when the broker next retries. Measured on RabbitMQ 4.4: while 100 one-second delays to a full queue were refused, 5 one-second delays to another queue arrived within 43 ms of being due, where before they waited 3 minutes or more. An instance subscription's delayed retries, and those of a target whose landing queue was deleted, still come straight from the level, so 32 of them refused hold up the level for every queue under the prefix.
  - Don't give queues that get delayed messages or delayed retries a length limit with `reject-publish`. A quorum queue takes a policy's `overflow` over its own argument.
  - Leave `<prefix>.delay.*`, `<prefix>.landing.*` and `<prefix>.discard` out of broad policies. A `max-length` makes a level or landing queue refuse, which holds up the level before it; an `overflow` other than `reject-publish` makes it dead-letter at most once; a shorter `message-ttl` ends delays early; an `expires` deletes the level or landing queue, with its messages, because it never has consumers. `overflow: reject-publish` makes `<prefix>.discard`, which has a limit of 0, keep one message and refuse every one after it.
  - To have a refusing target's delays resume sooner, lower the timeout in `advanced.config` (there is no `rabbitmq.conf` key): `[{rabbit, [{dead_letter_worker_publisher_confirm_timeout, 30000}]}].` The broker then retries refused messages every 30 seconds instead of every 3 minutes, and a target that takes longer than that to confirm gets the message twice.
  - The same timeout applies after a broker restart: a worker that passes a message on to a queue that has not recovered yet tries again only when it expires. Measured on RabbitMQ 4.4 with about 850 quorum queues, delays due around a restart arrived up to 6 minutes late, none lost; with 120 queues, within 3 seconds. Lowering the timeout shortens this too.
  - With `ManagementEndpoint`, the transport warns about these policies when it declares a queue or a landing queue and from `GetStatsAsync`, and warns when a level or a landing queue has had 32 or more expired messages waiting for their next hop (`messages_dlx` on its queue) for a minute, naming the landing queue's target. Watch `messages_dlx` on `<prefix>.delay.*` and `<prefix>.landing.*` in your own monitoring as well.
- **Flow control**: each receiver has its own channel; the broker pushes deliveries into a buffer, up to a prefetch of twice the handler concurrency (Foundatio's `PrefetchCount`), the messages being handled plus as many ahead. A caller holding a whole prefetch of unsettled messages still receives: the receiver starts a fresh consumer and cancels the old one, whose deliveries can still be settled.
- **Headers**: application headers are AMQP headers with UTF-8 string values, so other clients see them; the id is the AMQP message id (or `x-foundatio-id` when longer than 255 bytes) and the timestamp is when it was sent. Names the broker or RabbitMQ.Client set or route by (`x-*`, `CC`, `BCC`, and `traceparent`, `tracestate` and `baggage`, which the client replaces while it is traced) travel as `x-foundatio-h-<name>`. Headers too large for the AMQP properties frame (more than 64 KiB, or a name over 255 bytes) move into an envelope at the start of the body. Messages from other producers are read as they are: their headers that don't start with `x-` become headers.
- **Size**: `MaxMessageSize` (16 MiB) is the broker's `max_message_size`; messages may be that less 16 KiB as `MessageSize` measures them.
- **Connections**: the transport opens one connection to publish and declare on and one for its receivers, with automatic recovery off: it opens a new one when it next needs it, and Foundatio replaces the receivers of a lost one. `Hosts` lists hosts to fail over between: each connection tries them in random order, moving on from one that refuses it or does not complete the AMQP handshake within the factory's `HandshakeContinuationTimeout` (10 seconds), such as a paused node or a load balancer whose backend is down. `ConfigureConnectionFactory` adjusts the factory (TLS, heartbeats, that timeout).
- **Clusters**: set `cluster_partition_handling = pause_minority` in `rabbitmq.conf`. With the default, `ignore`, a node cut off from the rest of the cluster keeps its clients' connections: their sends wait for confirms that never come until `PublishTimeout`, and their receivers get nothing until `net_ticktime` (about a minute) makes the node drop them; when every client is connected to that node, the whole app stops. With `pause_minority` the node closes its client connections at once, and `Hosts` failover reconnects them to the majority.
- **Provisioning**: exchanges, queues and bindings are declared on first use, always with the same arguments. One declared elsewhere with other arguments fails with `MessageBusException` naming it; delete it, or use another `Prefix`.
- **Deletion**: `DeleteAsync` deletes the source's queue and dead-letter queue (or only the dead-letter queue), with their landing queues; receivers open on it, in any process, are cancelled by the broker and replaced. A subscription's topic exchange stays. To remove a whole prefix (a test run's or a development environment's), stop its handlers and call `RabbitMQMessageTransport.DeleteAllAsync()` on a transport with that `Prefix` and a `ManagementEndpoint`, which lists the names (AMQP cannot): it deletes every queue and exchange under the prefix, with their messages, delay levels, landing queues and the discard queue included, and returns how many. A prefix that is this one followed by `.` and a kind of name (`myapp.queue` beside `myapp`) is deleted with it.

**Monitoring**: `GetStatsAsync(source)` counts a queue's or durable subscription's messages without declaring anything; a source that does not exist counts as empty, and an instance subscription returns `null`.

- `Queued` and `DeadLettered` are the ready messages of the queue and its dead-letter queue, from passive declares (one round trip each), current at the moment of the call.
- Without `ManagementEndpoint`, `InFlight` is `null`: AMQP does not report delivered, unacknowledged messages, and they are counted nowhere.
- With `ManagementEndpoint` (credentials from its URI, or else the connection string's), `InFlight` is the queue's `messages_unacknowledged` from the management API. It includes the prefetch, messages a receiver has buffered and not handed to a handler yet (twice its concurrency at first, more for fast handlers), so it is higher than the number of handlers running. It lags by up to the API's statistics interval, 5 seconds by default (`collect_statistics_interval`), so a message just delivered may briefly be counted in neither `Queued` nor `InFlight`.
- `Delayed` is `null`: delayed messages and delayed retries wait in delay queues every source shares.
- With `ManagementEndpoint` and delayed delivery, a call also has the delay levels, landing queues and the discard queue inspected, at most every 15 seconds and without waiting for it, and logs the warnings described under **Targets that refuse delayed messages**.

Limits: groups are not ordered and messages are not deduplicated; a crash between an abandon's or a dead-letter's copy and the original's acknowledgement delivers both; messages a receiver had buffered but not handed out count one more delivery when its connection is lost; delays have one-second resolution. The tests ran against a local broker started through Aspire.

## 📦 Provider Implementations

| Provider | Caching | Queues | Messaging | Storage | Locks |
|----------|---------|--------|-----------|---------|-------|
| [In-Memory](https://foundatio.dev/guide/implementations/in-memory) | ✅ | ✅ | ✅ | ✅ | ✅ |
| [Redis](https://github.com/FoundatioFx/Foundatio/tree/main/src/Foundatio.Redis) | ✅ | ✅ | ✅ | ✅ | ✅ |
| [Azure Storage](https://github.com/FoundatioFx/Foundatio.AzureStorage) | | ✅ | | ✅ | |
| [Azure Service Bus](https://github.com/FoundatioFx/Foundatio/tree/main/src/Foundatio.AzureServiceBus) | | ✅ | ✅ | | |
| [AWS (S3/SQS/SNS)](https://github.com/FoundatioFx/Foundatio/tree/main/src/Foundatio.AWS) | | ✅ | ✅ | ✅ | |
| [RabbitMQ](https://github.com/FoundatioFx/Foundatio/tree/main/src/Foundatio.RabbitMQ) | | | ✅ | | |
| [Kafka](https://github.com/FoundatioFx/Foundatio/tree/main/src/Foundatio.Kafka) | | | ✅ | | |
| [Aliyun](https://github.com/FoundatioFx/Foundatio.Aliyun) | | | | ✅ | |
| [SFTP](https://github.com/FoundatioFx/Foundatio.Storage.SshNet) | | | | ✅ | |

## 📚 Learn More

**👉 [Complete Documentation](https://foundatio.dev)**

### Delayed Message Delivery

Foundatio.RabbitMQ supports delayed message delivery via the `DeliveryDelay` option on `PublishAsync`.

**Current behavior:**

1. **RabbitMQ < 4.3 with plugin installed**: If the [`rabbitmq_delayed_message_exchange`](https://github.com/rabbitmq/rabbitmq-delayed-message-exchange/) plugin is detected, it is used for delayed delivery. A warning is logged because the plugin is deprecated and will not work on RabbitMQ 4.3+.
2. **RabbitMQ < 4.3 without plugin**: Falls back to an in-memory delay scheduler provided by `MessageBusBase`. Messages are held in process memory and delivered after the delay. **This is not durable** -- delayed messages are lost if the process restarts.
3. **When the RabbitMQ server version is detected as >= 4.3**: The plugin probe is skipped (the plugin depends on Mnesia, which was removed in 4.3), and the in-memory fallback is used automatically. If the server version cannot be determined from `ServerProperties["version"]`, the probe may still be attempted before falling back.

**Migration guidance:**

The `rabbitmq_delayed_message_exchange` plugin is [archived and no longer maintained](https://github.com/rabbitmq/rabbitmq-delayed-message-exchange/). RabbitMQ 4.3 removes Mnesia, making the plugin incompatible. If you rely on delayed messages:

- On RabbitMQ < 4.3: The plugin still works but logs a deprecation warning at startup.
- On RabbitMQ >= 4.3: Delayed messages use the in-memory fallback automatically. Be aware that these are not durable across process restarts.
- For durable delayed delivery on RabbitMQ 4.3+, use the [message transport](#message-transport-preview), whose delays wait in delay queues on the broker, or an external scheduler.

### RabbitMQ 4.3 Feature Support

**Supported (AMQP 0.9.1 compatible):**

- 32 strict message priority levels on quorum queues (via `UseMessagePriority()`)
- Delayed retries with linear backoff (via `UseDelayedRetries()`)
- Per-queue consumer timeouts (via `ConsumerTimeout()`)
- Single active consumer (via `UseSingleActiveConsumer()`)

**Not supported (require AMQP 1.0 protocol):**

- `x-opt-delivery-time` annotation -- per-message delayed retry override via the `modified` disposition outcome. AMQP 0.9.1 `basic.nack`/`basic.reject` do not support annotations.
- `x-opt-delivery-delay` annotation -- relative delay for the enterprise Message Scheduler / Delayed Queue plugin.
- Rejected-by and rejection reason -- returned to publishers in the AMQP 1.0 `Rejected` outcome.
- Consumer activity notification -- signaled via AMQP 1.0 flow frames for single active consumer state transitions.

This library uses the `RabbitMQ.Client` package (AMQP 0.9.1). To use AMQP 1.0 features, consider the [Amqp.Net Lite](https://github.com/Azure/amqpnetlite) library or the [RabbitMQ AMQP 1.0 .NET client](https://github.com/rabbitmq/rabbitmq-amqp-dotnet-client).

### OpenTelemetry

Foundatio automatically propagates W3C trace context (`traceparent` / `tracestate`) through message headers. On publish, the current `Activity.Id` is stored as the message's `CorrelationId`; on receive, Foundatio starts a new `Activity` parented to that ID, linking consumer spans back to the publisher's trace.

To collect Foundatio's application-level message spans, add the `"Foundatio"` source:

```csharp
.AddSource("Foundatio")
```

For additional **transport-level** visibility (AMQP channel operations, network round-trips), the `RabbitMQ.Client` 7.x library emits its own spans:

```csharp
.AddSource("RabbitMQ.Client.*")
```

A complete tracing setup:

```csharp
services.AddOpenTelemetry().WithTracing(tracing =>
{
    tracing.AddSource("Foundatio");          // message publish/handle spans
    tracing.AddSource("RabbitMQ.Client.*");  // AMQP transport spans (optional)
    tracing.AddOtlpExporter();
});
```

> **Note:** The [`RabbitMQ.Client.OpenTelemetry`](https://www.nuget.org/packages/RabbitMQ.Client.OpenTelemetry/) package (currently pre-release) is NOT required -- Foundatio handles cross-process trace propagation at the application level. That package adds an alternative propagation mechanism at the transport level which is redundant when using Foundatio.

### Core Features

- [Getting Started](https://foundatio.dev/guide/getting-started) - Installation and setup
- [Caching](https://foundatio.dev/guide/caching) - In-memory, Redis, and hybrid caching with invalidation
- [Queues](https://foundatio.dev/guide/queues) - FIFO message delivery with lock renewal and retry policies
- [Locks](https://foundatio.dev/guide/locks) - Distributed locking with null handling patterns
- [Messaging](https://foundatio.dev/guide/messaging) - Pub/sub with size limits and notification patterns
- [File Storage](https://foundatio.dev/guide/storage) - Unified file API across providers
- [Jobs](https://foundatio.dev/guide/jobs) - Background job processing and hosted service integration

### Advanced Topics

- [Resilience](https://foundatio.dev/guide/resilience) - Retry policies, circuit breakers, and timeouts
- [Serialization](https://foundatio.dev/guide/serialization) - Serializer configuration and performance
- [Dependency Injection](https://foundatio.dev/guide/dependency-injection) - DI setup and patterns
- [Configuration](https://foundatio.dev/guide/configuration) - Options and settings

## 📦 CI Packages (Feedz)

Want the latest CI build before it hits NuGet? Add the Feedz source and install the pre-release version:

```bash
dotnet nuget add source https://f.feedz.io/foundatio/foundatio/nuget -n foundatio-feedz
dotnet add package Foundatio.RabbitMQ --prerelease
```

Or add to your `NuGet.config`:

```xml
<configuration>
  <packageSources>
    <add key="foundatio-feedz" value="https://f.feedz.io/foundatio/foundatio/nuget" />
  </packageSources>
  <packageSourceMapping>
    <packageSource key="foundatio-feedz">
      <package pattern="Foundatio.*" />
    </packageSource>
  </packageSourceMapping>
</configuration>
```

## 🤝 Contributing

Contributions are welcome! Please feel free to submit a Pull Request. See our [documentation](https://foundatio.dev) for development guidelines.

**Development Setup:**

1. Clone the [Foundatio repository](https://github.com/FoundatioFx/Foundatio)
2. Open `Foundatio.slnx` in Visual Studio or VS Code
3. Run `dotnet build` to build
4. Run `dotnet test` to run tests

## 📄 License

Apache 2.0 License

## Thanks to all the people who have contributed

[![contributors](https://contributors-img.web.app/image?repo=foundatiofx/Foundatio.RabbitMQ)](https://github.com/foundatiofx/Foundatio.RabbitMQ/graphs/contributors)
