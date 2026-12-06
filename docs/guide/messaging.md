---
head:
  - - script
    - {}
    - "addEventListener('DOMContentLoaded', () => { const id = decodeURIComponent(location.hash.slice(1)); if (id && !document.getElementById(id)) location.replace('/guide/message-bus' + location.hash) })"
---

# Messaging

Send commands to one consumer, or publish events to every interested service. Handlers are plain classes resolved from DI; Foundatio takes care of serialization, retries, dead letters, concurrency, lease renewal and graceful shutdown.

> This replaces `IQueue<T>` and `IMessageBus` for new code. Both remain available, documented under [Queues (legacy)](./queues) and [Message Bus (legacy)](./message-bus); see [Migrating](./migrating-to-messaging) to move existing code, or to [use both APIs side by side](./migrating-to-messaging#mixing-imessagebus-and-imessageclient).

## Quick start

```csharp
using Foundatio.Messaging;              // IMessageClient, IEventSubscriber, IMessageHandler<T>, [Message], options
using Foundatio.Messaging.Transport;    // every provider's options, such as RedisMessageTransportOptions
using Foundatio.Resilience;             // RetryPolicy
// AddFoundatioMessaging and the providers' Use... methods need no using: they are in Microsoft.Extensions.DependencyInjection.

// Contracts: plain records with stable names
[Message("orders.order-placed")] public record OrderPlaced(int OrderId, string Email);
[Message("orders.send-receipt")] public record SendReceipt(int OrderId, string Email);

// Handlers
public class OrderPlacedHandler(IMessageClient messages) : IMessageHandler<OrderPlaced>
{
    public Task HandleAsync(OrderPlaced order, IMessageContext context, CancellationToken ct)
        => messages.SendAsync(new SendReceipt(order.OrderId, order.Email), cancellationToken: ct);
}

public class SendReceiptHandler(IEmailSender email) : IMessageHandler<SendReceipt>
{
    public Task HandleAsync(SendReceipt receipt, IMessageContext context, CancellationToken ct)
        => email.SendReceiptAsync(receipt.Email, receipt.OrderId, ct);
}

// Registration
builder.Services.AddFoundatioMessaging(m => m
    .UseServiceName("orders")             // names this service's subscriptions
    .UseInMemory()                        // or UseRedis(...), UseSqs(...), UseKafka(...), UseAzureServiceBus(...), UseAzureStorageQueues(...), UseRabbitMQ(...) or UseSqlServer(...); see Transports
    .AddSubscriber<OrderPlacedHandler>()  // events
    .AddConsumer<SendReceiptHandler>());  // commands

// Anywhere
app.MapPost("/orders", (IMessageClient messages) => messages.PublishAsync(new OrderPlaced(1, "a@b.com")));
```

Registered handlers start receiving when the host starts. A process that registers no handlers only sends.

## Transports

`UseInMemory()` keeps messages in the process, which suits tests and a single instance. To run several instances, use a broker. Each provider package adds a `Use...` method to the builder, with no extra `using`; the options types are in `Foundatio.Messaging.Transport`.

- The service provider creates the transport and disposes it when the host shuts down.
- `LoggerFactory` and `TimeProvider` come from the service provider unless the options set them.
- Every provider's `Use...` method has the same overloads: `(connectionString, options)`, `(options)` with the connection string in `options.ConnectionString` (Kafka: `BootstrapServers`), `(Func<IServiceProvider, TOptions>)` that builds the options, connection string included, for example from configuration, and, where the SDK has one, `(client, options)` for a client you own, such as an `IConnectionMultiplexer`, a `ServiceBusClient`, an `IConnection` or the SQS and SNS clients. Without a connection string or client, Redis, SQS, Service Bus, Azure Storage and RabbitMQ use the client registered in DI.
- The same `Use...` methods choose the [topics' transport](#topics-on-another-transport) inside `ForTopics(t => ...)`.
- One transport carries all of an app's queues and topics, and `AddLegacyMessageBus()` uses it too, unless you give [topics a transport of their own](#topics-on-another-transport). The last `Use...` call wins.
- `AddFoundatioMessaging` calls add up, so a shared library can choose the transport and map message names while each process adds its own handlers. To choose the transport from configuration, branch in your code: `if (useRedis) m.UseRedis(); else m.UseInMemory();`.
- Bodies are serialized with `MessagingOptions.Serializer`, or the `ISerializer` registered in DI, or a JSON serializer when neither is set. Services that share a queue or topic must use compatible serializers.

### Using Redis

`dotnet add package Foundatio.Redis`. The transport uses Redis Streams. It needs Redis 6.2 or later, or Valkey, on a single server, Sentinel or a cluster.

```csharp
builder.Services.AddSingleton<IConnectionMultiplexer>(await ConnectionMultiplexer.ConnectAsync("localhost"));
builder.Services.AddFoundatioMessaging(m => m
    .UseRedis(new RedisMessageTransportOptions { Prefix = "myapp:messaging" })   // or UseRedis() for the defaults
    .UseServiceName("billing")
    .AddConsumer<SendReceiptHandler>());
```

- `UseRedis()` uses the `IConnectionMultiplexer` registered in DI, and the host fails to start without one. To use another connection, call `UseRedis(connection, options)`. Either way the connection stays yours; the transport doesn't close it.
- `UseRedis(builder.Configuration.GetConnectionString("Redis")!)` connects for you instead: it registers the `IConnectionMultiplexer`, which jobs (`UseRedis` with the same string), caches and locks can share, and the host disposes it.
- It orders groups, honors `DeduplicationId`, and delays messages for any length of time.
- Messages live in Redis memory. Set `maxmemory-policy noeviction`, and bound dead letters with `DeadLetterMaxLength` or `DeadLetterRetention`.
- See the [Redis README](https://github.com/FoundatioFx/Foundatio/tree/main/src/Foundatio.Redis#redis-message-transport) for every option, memory use and latency.

### Using SQS

`dotnet add package Foundatio.AWS`. Queues are SQS queues; topics are SNS topics, and each subscription is an SQS queue subscribed to its topic.

```csharp
builder.Services.AddFoundatioMessaging(m => m
    .UseSqs(new SqsMessageTransportOptions { ConnectionString = "Region=us-east-1", Prefix = "prod-" })
    .UseServiceName("billing")
    .AddConsumer<SendReceiptHandler>());

// Or build the options from configuration
m.UseSqs(sp => new SqsMessageTransportOptions
{
    ConnectionString = sp.GetRequiredService<IConfiguration>().GetConnectionString("Sqs"),
    Prefix = "prod-"
});
```

- `UseSqs("Region=us-east-1")` takes the connection string alone. Without one (`UseSqs()`), the `IAmazonSQS` and `IAmazonSimpleNotificationService` registered in DI are used (`AddAWSService<IAmazonSQS>()`), or, with neither registered, the default AWS credential and region resolution, such as an IAM role. `UseSqs(sqs, sns, options)` takes the clients.
- Standard queues neither order groups nor deduplicate. Set `Fifo = true` for both, at lower throughput, or `FifoWhere = destination => destination.Name.StartsWith("ledger.")` for only the queues and topics that need them.
- An empty `Prefix` shares queue names with `SQSQueue<T>` and `SQSMessageBus`. Use a prefix while they run side by side.
- See the [AWS README](https://github.com/FoundatioFx/Foundatio/tree/main/src/Foundatio.AWS#message-transport-preview) for delays, quotas and the IAM actions the transport needs.

### Using Kafka

`dotnet add package Foundatio.Kafka`. Queues and topics are Kafka topics, and each queue and durable subscription reads its topic as a consumer group.

```csharp
builder.Services.AddFoundatioMessaging(m => m
    .UseKafka("localhost:9092")
    .UseServiceName("billing")
    .AddConsumer<SendReceiptHandler>());

// Or with options
m.UseKafka(new KafkaMessageTransportOptions { BootstrapServers = "broker:9092", Partitions = 6, ReplicationFactor = 3 });
```

- It orders groups and delays messages through delay topics. It doesn't deduplicate, and leases never expire.
- Competing instances share a topic's partitions, so create topics with at least as many partitions as you run instances.
- A consumer that crashes keeps its partitions until the group's session timeout ends (45 seconds by default), so their messages wait that long; the README says how to shorten it.
- See the [Kafka README](https://github.com/FoundatioFx/Foundatio/tree/main/src/Foundatio.Kafka#message-transport-preview) for how it maps to Kafka, retention and limits.

### Using Azure Service Bus

`dotnet add package Foundatio.AzureServiceBus`. Queues are Service Bus queues, topics are topics, and each subscription is a topic subscription.

```csharp
builder.Services.AddFoundatioMessaging(m => m
    .UseAzureServiceBus(builder.Configuration.GetConnectionString("ServiceBus")!)
    .UseServiceName("billing")
    .AddConsumer<SendReceiptHandler>());

// Or with options, for example Microsoft Entra ID and sessions
m.UseAzureServiceBus(new AzureServiceBusMessageTransportOptions
{
    FullyQualifiedNamespace = "my-namespace.servicebus.windows.net",
    Credential = new DefaultAzureCredential(),
    RequiresSession = true
});
```

- Without a connection in the options (`UseAzureServiceBus()`), it uses the `ServiceBusClient` and `ServiceBusAdministrationClient` registered in DI, which stay yours.
- Without options it neither orders groups nor deduplicates. `RequiresSession = true` orders groups with sessions and `RequiresDuplicateDetection = true` deduplicates; entities must be created in the same mode.
- Delays are scheduled messages, for any length of time. Leases follow each entity's lock duration (1 minute by default, at most 5), renewed by Foundatio.
- The transport creates queues, topics and subscriptions as it needs them. Set `CreateEntities = false` when they are provisioned for you.
- See the [Azure Service Bus README](https://github.com/FoundatioFx/Foundatio/tree/main/src/Foundatio.AzureServiceBus#message-transport-preview) for names, sessions, sizes and the emulator.

### Using Azure Storage Queues

`dotnet add package Foundatio.AzureStorage`. Queues are Storage queues. Storage has no topics, so each durable subscription is a queue of its own, and a publish sends a copy to each of its topic's subscription queues.

```csharp
builder.Services.AddFoundatioMessaging(m => m
    .UseAzureStorageQueues(builder.Configuration.GetConnectionString("AzureStorage")!)
    .UseServiceName("billing")
    .AddConsumer<SendReceiptHandler>());

// Or with options, for example Microsoft Entra ID
m.UseAzureStorageQueues(new AzureStorageQueueMessageTransportOptions
{
    ServiceUri = new Uri("https://myaccount.queue.core.windows.net"),
    Credential = new DefaultAzureCredential(),
    Prefix = "prod-"
});
```

- Without a connection in the options (`UseAzureStorageQueues()`), it uses the `QueueServiceClient` registered in DI, which stays yours.
- It doesn't order groups or deduplicate. Delays and leases are visibility timeouts, of up to 7 days. Messages never expire unless you set `MessageTimeToLive`.
- Storage can't long-poll, so receivers poll, backing off to `MaxPollInterval` (2 seconds) while the queue is empty: a message sent from another process can wait that long, and each idle receiver makes a billed request every 2 seconds. Sends through the same process wake its receivers at once.
- Messages can be 46 KiB with their headers; store larger payloads with `IFileStorage` and send a reference. Dead letters go to a `-poison` queue and never expire.
- A publish lists the topic's queues and sends to each, so it takes two round trips, and it isn't atomic: when one subscription's send fails, the others still get the message and the publish throws, so a retry sends them a second copy.
- See the [Azure Storage README](https://github.com/FoundatioFx/Foundatio/tree/main/src/Foundatio.AzureStorage#message-transport-preview) for names, polling cost, counts and Azurite.

### Topics on another transport

`ForTopics` puts topics on a second transport: every publish, every subscriber of either scope with its retries and dead letters, and the legacy bus of `AddLegacyMessageBus()`. Queues stay on the transport outside it: sends and their delay hops, and consumers with their retries and dead letters. Inside it, choose the transport with the same `Use...` calls; its builder offers nothing else, so handlers and settings go outside it.

For example, queues on Azure Storage Queues, which are durable and cheap but poll, and events on Redis, which pushes them to WebSocket fan-out and `CacheLockProvider` at once:

```csharp
builder.Services.AddSingleton<IConnectionMultiplexer>(await ConnectionMultiplexer.ConnectAsync("localhost"));
builder.Services.AddFoundatioMessaging(m => m
    .UseAzureStorageQueues(builder.Configuration.GetConnectionString("AzureStorage")!)
    .ForTopics(t => t.UseRedis())
    .UseServiceName("billing")
    .AddLegacyMessageBus()
    .AddConsumer<EventPostHandler>()                                      // Storage Queues
    .AddSubscriber<EntityChangedHandler>(new SubscriptionOptions { Scope = SubscriptionScope.Instance }));   // Redis
```

- Processes that share a topic must all put topics on the same transport, and the same goes for queues. `ForTopics(t => t.UseInMemory())` keeps every publish, and the legacy bus's cache invalidations, inside one process, so use it only in a single-process app or a test.
- Each transport's limits apply to its own traffic: `MaxPublishDelay` and the message size of the topics' transport to publishes, those of the queues' transport to sends.
- `IMessageAdmin`, `IWorkMonitor` backlogs, health checks and the `messaging.system` of metrics and traces read each source on its own transport; replayed dead letters go back to their source's transport. To test your split, build the app's services without the harness and check `IMessageAdmin.GetTransportName(source)`, the `messaging.system` of metrics and traces, for example `Assert.Equal("redis", admin.GetTransportName(admin.GetSubscription<EntityChanged>()))`. At startup the host logs which transport each kind uses, for example `Messaging uses azurestoragequeue for queues and redis for topics`.
- The service provider creates and disposes each transport, except one you pass as an instance. The [test harness](#testing) ignores `ForTopics`, as it does `Use...` calls: its in-memory transport, or `Transport`, carries both.
- Topics can't be split further, by message type: a type's topic is on the topics' transport.

### Using RabbitMQ

`dotnet add package Foundatio.RabbitMQ`. It needs RabbitMQ 4. Queues and subscriptions are quorum queues; topics are fanout exchanges, and each durable subscription is a queue bound to its topic's exchange.

```csharp
builder.Services.AddFoundatioMessaging(m => m
    .UseRabbitMQ("amqp://guest:guest@localhost:5672")
    .UseServiceName("billing")
    .AddConsumer<SendReceiptHandler>());

// Or with options, on the IConnection registered in DI (for example by Aspire's AddRabbitMQClient)
m.UseRabbitMQ(new RabbitMQMessageTransportOptions { Prefix = "myapp" });
```

- Without a `ConnectionString`, `UseRabbitMQ` uses the `IConnection` registered in DI, and the host fails to start without one; that connection stays yours. With one, the transport opens and closes its own connections.
- It delays messages for up to about 8.5 years, in whole seconds, through delay queues on the broker that need no plugin and survive restarts. It doesn't order groups or deduplicate, and leases never expire.
- A handler that holds a message longer than the broker's `consumer_timeout` (30 minutes by default) loses the message, which is delivered again; raise it for long handlers with the transport's `ConsumerTimeout` (RabbitMQ 4.3 or later) or a `consumer-timeout` policy, or use jobs.
- Sends wait for the broker's confirms for at most `PublishTimeout` (30 seconds), then throw `MessageBusException`. `Hosts` lists nodes to fail over between. On a cluster, set `cluster_partition_handling = pause_minority`: with the default, a node cut off from the others keeps its clients, whose sends time out and whose receivers get nothing for about a minute.
- See the [RabbitMQ README](https://github.com/FoundatioFx/Foundatio/tree/main/src/Foundatio.RabbitMQ#message-transport-preview) for how it maps to RabbitMQ, headers, counts and limits.

### Using SQL Server

`dotnet add package Foundatio.SqlServer` keeps messages in SQL Server 2016 or later, or Azure SQL: no broker to run, and sends can be part of your own transaction.

```csharp
builder.Services.AddFoundatioMessaging(m => m
    .UseSqlServer(builder.Configuration.GetConnectionString("App")!)
    .UseServiceName("billing")
    .AddConsumer<SendReceiptHandler>());
```

- Every queue, subscription and dead-letter queue is a set of rows of one `messages` table in the `foundatio` schema, created on first use; set `CreateSchema = false` and run `SqlServerMessageTransport.GetSchemaScript(options)` in your migrations to create it yourself. A publish copies the message to each of the topic's subscriptions in one statement.
- Receives lease messages with `UPDLOCK, READPAST` on the database's clock. Delays and retry delays are unlimited, and `DeduplicationId` is honoured for `DeduplicationWindow` (5 minutes). It doesn't order groups.
- Sends through the same process wake its receivers at once. For messages other processes send, each process runs one query per transport while a receiver waits (`WatchForNewMessages`, on by default): it reads the end of the `messages` table every few milliseconds, skipping rows other transactions hold, so a waiting receiver gets a message about 10 ms after another process sends it. Receivers also poll, backing off to `MaxPollInterval` (a second), which finds delayed messages coming due, retries and anything the watch misses.
- Messages can be 16 MiB with their headers (`MaxMessageSize`, up to 1 GiB), but every message is a row in your database's log; store large payloads elsewhere and send a reference.
- Names are at most 200 characters and compare case-sensitively.

Sends and publishes can be written in your own SQL Server transaction, with no outbox: see [Sending in a transaction](#sending-in-a-transaction).

## Send or publish?

| | `SendAsync` (command) | `PublishAsync` (event) |
|---|---|---|
| Who gets it | One consumer | Every subscribing service |
| Register with | `AddConsumer<THandler>()` | `AddSubscriber<THandler>()` |
| Replicas of one service | Compete | Compete for the service's copy |
| While no one is listening | Waits in the queue | Copies wait in each existing subscription; with no subscriptions it is dropped ([provision them](#subscriptions-for-services-that-start-later)) |

`AddConsumer<THandler>()` and `AddSubscriber<THandler>()` register every `IMessageHandler<T>` the class implements. For a class that handles a command and subscribes to an event, name the message type, so the command gets only a queue and the event only a subscription:

```csharp
m.AddConsumer<OrderWorkflowHandler, PlaceOrder>()
 .AddSubscriber<OrderWorkflowHandler, OrderShipped>();
```

Mixing them up delivers nothing. Declare which a type is where producers see it, and the wrong call throws in every process, a web app that only sends included:

```csharp
[Message("orders.place-order", Kind = MessageKind.Command)] public record PlaceOrder(int OrderId);
m.MapMessage<OrderPlaced>("orders.order-placed", kind: MessageKind.Event);
m.UseMessageConventions(c => c.Kind = type => typeof(ICommand).IsAssignableFrom(type) ? MessageKind.Command
    : typeof(IEvent).IsAssignableFrom(type) ? MessageKind.Event : MessageKind.Unspecified);
```

Publishing a command, sending an event, or subscribing to a command with `IEventSubscriber.SubscribeAsync` throws `InvalidOperationException`, and a host whose consumer handles an event, or whose subscriber handles a command, fails to start. A type that declares nothing is checked only against your app's own handlers: the first time it is sent while your app only subscribes to it, or published while your app only consumes it, a warning is logged suggesting the other call.

For "every running instance" (local caches, pushing to WebSocket clients) use an instance-scoped subscriber:

```csharp
m.AddSubscriber<InvalidateLocalCache>(new SubscriptionOptions { Scope = SubscriptionScope.Instance });

// or at runtime, until disposed, with the IEventSubscriber from the service provider
await using var subscription = await subscriber.SubscribeAsync<OrderPlaced>((order, context, ct) => hub.NotifyAsync(order, ct));
```

Each instance opens one subscription per topic it subscribes to, and an event type has its own topic by default. So a handler class of six event types opens six instance subscriptions in every instance, and on Redis each one is a stream with its own heartbeat. To use one, route the types to one topic, the way the legacy bus carried every type on one topic:

```csharp
m.MapMessage<PlanChanged>("plan-changed", topic: "notifications")
 .MapMessage<SystemNotification>("system-notification", topic: "notifications")
 .AddSubscriber<NotificationBroker>(new SubscriptionOptions { Scope = SubscriptionScope.Instance });
```

Map them the same way in every service that publishes or subscribes to them. A service that subscribes to only some of the topic's types still receives the others and skips them.

### Subscriptions for services that start later

A service's subscription exists once the service has started at least once. Until then, events published to its topic don't reach it: on a first deployment, or a rolling deploy where the producer starts before a new subscriber, those events are lost. A producer that knows who subscribes can create their subscriptions when it starts:

```csharp
services.AddFoundatioMessaging(m => m
    .UseServiceName("web")
    .ProvisionSubscription<OrderPlaced>("billing")
    .ProvisionSubscription<OrderPlaced>("shipping"));
```

- The name is the subscribing service's `UseServiceName`, or its subscriber's `SubscriptionOptions.Name` when it sets one. Map `OrderPlaced` the same way in both services, so they agree on the topic.
- The host creates them when it starts, before its own handlers start, on the topics' transport. It doesn't receive from them, join a Kafka consumer group or open a RabbitMQ consumer, so a subscription the service already receives from isn't disturbed, and creating one that exists changes nothing. If the broker can't be reached then, the error is logged and creating it is retried in the background.
- Any process may do it, including one that only publishes. Each process that publishes the event before its subscribers start needs it.
- A provisioned subscription is durable: one that no service ever receives from keeps the copies it gets until you delete it with `IMessageAdmin.DeleteAsync`, or until the broker's own retention removes them:
  - **Kafka**: the topic's `retention.ms` deletes old records, and the broker forgets the committed offsets of a group with no members after `offsets.retention.minutes` (7 days by default). The next start then provisions the group again at the end of the topic, skipping what was published meanwhile. So provisioning bridges a subscriber that starts within the offsets retention, not one that never starts.
  - **SQS**: messages expire after the queue's `MessageRetentionPeriod` (4 days by default, at most 14).
  - **Azure Service Bus**: messages expire after the subscription's default time to live.
  - Redis and RabbitMQ keep them, in the memory or disk they have; Azure Storage too, unless the transport's `MessageTimeToLive` is set.

Commands don't need this: a send waits in its queue whether or not a consumer has started.

### Service names and shared subscriptions

A service's subscription to a topic is named after the service, set with `m.UseServiceName("billing")`. The broker keeps the subscription under that name, so choose it deliberately: two services with the same name split each other's events, and renaming a service starts new subscriptions that receive events published from then on, leaving the old ones' backlog behind. On every transport except the in-memory one, the host fails to start when a service-scoped subscriber has no name to use. Only the in-memory transport, and so the test harness, defaults it to the host's application name.

All subscribers of one topic in a service share that subscription, so they share each delivery:

- If one handler throws, every handler of that event runs again on the retry, so keep them all idempotent.
- They run with one `RetryPolicy`, `LeaseDuration` and `MaxConcurrency`. The host fails to start when handlers that share a subscription set different values. A value set on one handler and left unset on the other counts as different. Policies compare by value: two built the same way with `RetryPolicy.Exponential`, `Fixed` and `DoNotRetry` are equal, but two with `Delay` or `ShouldRetry` delegates you wrote yourself differ unless they share the instance.

To retry a handler on its own, with its own settings, give it a subscription of its own:

```csharp
m.AddSubscriber<SendWelcomeEmail>()   // subscription "billing"
 .AddSubscriber<SyncToCrm>(new SubscriptionOptions { Name = "billing-crm", RetryPolicy = RetryPolicy.None });
```

Moving a handler to a new subscription name, or renaming one, starts that subscription with events published from then on: events still waiting in the old subscription reach only the handlers left on it. A subscription that no handler uses any more keeps collecting copies until you delete it with `IMessageAdmin.DeleteAsync`. The same rules apply to instance subscribers of one topic, and to consumers of message types that you route to one queue.

## Handling outcomes

- **Return** to complete the message.
- **Throw** to retry. The default policy makes 5 attempts, waiting about 1s, 4s, 16s and 64s; then the message is dead-lettered.
- **Decide without throwing**: `context.DeadLetter("invalid sku")` or `context.Retry(TimeSpan.FromMinutes(1))`.
- **Act once it finally fails**: implement [`IDeadLetterHandler<T>`](#acting-when-a-message-is-dead-lettered) on the handler.

```csharp
m.AddConsumer<ImportHandler>(new HandlerOptions
{
    MaxConcurrency = 4,                                  // per instance; default: processor count
    LeaseDuration = TimeSpan.FromMinutes(5),             // renewed automatically while handling
    RetryPolicy = RetryPolicy.Default.DoNotRetry<ValidationException>()
});
```

Build a policy with `RetryPolicy.Exponential(initial, max, maxAttempts: 5)` (four times longer after each attempt, ±20% jitter; the default is `Exponential(1s, 10min)` with 5 attempts) or `RetryPolicy.Fixed(delay, maxAttempts: 5)`, for example `RetryPolicy = RetryPolicy.Fixed(TimeSpan.FromSeconds(30), maxAttempts: 3)`. For your own delays, set `Delay` to `RetryPolicy.ExponentialDelay(initial, max)`, `RetryPolicy.FixedDelay(delay)` or a `Func<int, TimeSpan>` of the failed attempt (1-based): `new RetryPolicy { MaxAttempts = 3, Delay = attempt => TimeSpan.FromSeconds(attempt * 10) }`. `MaxAttempts` counts the first attempt. A handler without a `RetryPolicy` uses `MessagingOptions.DefaultRetryPolicy`, which you set with `m.Configure(o => o.DefaultRetryPolicy = ...)`.

A retry waits on the broker when it can delay it. When it can't (Kafka or RabbitMQ without delayed delivery, or a delay under the transport's `MinRetryDelay`, such as SQS's whole seconds), Foundatio holds the message in-process for the backoff. The message stays leased, and other messages use its handler slot meanwhile. At most 10 × `MaxConcurrency` messages per handler are held that way; further retries keep their slots until the backoff ends. A delay within 20% of `MinRetryDelay` is lengthened to it instead, so the default policy's first retry (about 1s) waits on the broker. Stopping the host releases held messages at once. Held messages show in `MessagingStatus` as `Held` rather than `Active`, and in the [`foundatio.messaging.source.processing`](./monitoring#scaling-on-the-backlog) gauge as `held`.

Settling doesn't keep a handler slot waiting on the broker: once a handler returns, the complete, abandon or dead-letter runs while the slot takes the next message. The message stays in flight until the settlement finishes, and only then is its outcome reported and shutdown done waiting for it. Up to 2 × `MaxConcurrency` settlements per handler run that way; past that a settlement keeps its slot until it finishes. In an ordered group, the group's next message still waits for the previous one to settle.

On SQS, Redis and Service Bus without sessions, receiving doesn't wait for a free handler slot either: while the handlers are busy, Foundatio receives full batches ahead of them, and the messages wait, leased and renewed, until a slot frees. How far it reads ahead adapts to how long your handlers and the broker's receives take, so a buffered message normally waits less than a second (or a quarter of the lease, if that's shorter); it doesn't read ahead for handlers that take longer than that, and reads ahead only as many messages as keep the buffered bodies within 16 MiB at their recent size. While the source is drained, only one receive long-polls. Buffered messages count as unsettled on the broker (in flight on SQS and Redis, queued on Service Bus), show in `MessagingStatus` as `Buffered` rather than `Active` (and as `buffered` in the `foundatio.messaging.source.processing` gauge), and hold back their group's later messages. Stopping the host handles them within the shutdown drain; any still buffered when it times out, or when a failed receiver is replaced, are released without running their handlers and delivered again.

To read handler options from configuration bound after your registrations, pass a factory: `m.AddConsumer<ImportHandler>(sp => new HandlerOptions { MaxConcurrency = sp.GetRequiredService<IOptions<ImportSettings>>().Value.Workers })`, or `AddSubscriber<THandler>(sp => new SubscriptionOptions { ... })`. It runs when the host starts. A consumer has no subscription, so passing `SubscriptionOptions` with a `Name` or `Scope` to `AddConsumer` throws.

`MessagingOptions`, which `m.Configure(...)` changes, is a standard options class: `services.Configure<MessagingOptions>(...)` and binding it from configuration work too, applied in the order they were registered.

Stopping the host doesn't cancel handlers at once. As soon as the host begins stopping, every handler stops receiving, and the job worker stops claiming, so nothing new starts during shutdown. Foundatio then waits up to `MessagingOptions.ShutdownTimeout` (20 seconds, set with `m.Configure(o => o.ShutdownTimeout = ...)`) for in-flight messages to finish, then fires their cancellation token and gives the handlers 5 more seconds; those messages are delivered again. Messaging and jobs drain at the same time, so keep each `ShutdownTimeout` plus 5 seconds under the host's `HostOptions.ShutdownTimeout` (30 seconds by default) and your orchestrator's grace period (30 seconds on Kubernetes). The legacy bus (`AddLegacyMessageBus`) keeps receiving during the drain, so draining work still gets other instances' cache invalidations, and stops, deleting its instance subscriptions, once the host has stopped.

Delivery is at least once: a crash or lost lease delivers a message again, so make handlers idempotent. A message is completed only after its handler returns, so a crash after a side effect and before the completion repeats the side effect too.

A handler that crashes the process every time (out of memory, a stack overflow, `Environment.FailFast`, a native crash) never fails an attempt, so its retry policy never runs out on its own, and every restart would receive the message and crash again. Foundatio tells such a message by the broker's delivery count: one delivered more than its policy's `MaxAttempts` plus 10 times is dead-lettered before its handlers run, with the reason "Delivered N times without being settled, more than the M attempts its retry policy allows plus 10 deliveries that are not attempts; the process may have crashed handling it", and its [`IDeadLetterHandler<T>`](#acting-when-a-message-is-dead-lettered) runs. The 10 are for deliveries the broker counts that end in no result: messages read ahead and released at shutdown, a group's messages released behind an earlier one that failed, lost leases and handlers interrupted by shutdown. Each of those also counts toward `context.Attempt`, as on brokers that count every receive. The delivery count survives a crash on every transport but Kafka, which restarts it from the committed offset, so there a message that crashes the process is delivered again until you deploy a fix or skip it. A Service Bus `MaxDeliveryCount`, or an SQS redrive policy, below that limit dead-letters the message on the broker first, without the dead-letter handler.

A send or publish through `IMessageClient` is not part of your database transaction unless you open a [transactional scope](#sending-in-a-transaction). Otherwise send after the transaction commits, and make handlers tolerate a message whose data was rolled back or not yet visible.

When the broker can't be reached to renew a lease (SQS, Redis, Service Bus), Foundatio cancels the handler's `CancellationToken` shortly before the lease ends (a quarter of the lease before, at most 5 seconds) and leaves the message unsettled, as the job worker does with a job's lease, so it doesn't keep running while the broker gives the message to another consumer. Pass the token on to whatever the handler awaits. Kafka and RabbitMQ leases don't expire, so failed renewals there never cancel a handler.

## Sending in a transaction

To commit messages, and jobs, with your changes, so a crash or rollback can't lose or orphan them, open a `TransactionalScope` around the writes and use the usual `IMessageClient` and `IJobClient`. Two providers open one:

```csharp
// Foundatio.EntityFrameworkCore: staged in the DbContext's outbox table, for every transport and job store
using (outbox.Begin(db))
{
    order.Status = OrderStatus.Placed;
    await messages.PublishAsync(new OrderPlaced(order.Id));
    await jobs.EnqueueAsync(new SendReceipt(order.Id));
    await db.SaveChangesAsync();
}

// Foundatio.SqlServer: written in your SQL Server transaction by the SQL Server transport and job store
await using var transaction = SqlServerTransactionScope.Begin(connection);
await connection.ExecuteAsync("UPDATE orders SET status = 'placed' WHERE id = @id", new { id }, transaction.Transaction);
await messages.PublishAsync(new OrderPlaced(id));
await jobs.EnqueueAsync(new SendReceipt(id));
await transaction.CommitAsync();
```

- The [outbox](./outbox) works with any transport and job store, and sends after the commit. The SQL Server scope needs no outbox, but only the [SQL Server transport](#using-sql-server) and [job store](./durable-jobs#using-sql-server) can write in it, on the connection's database. `new SqlServerTransactionScope(transaction)` joins a transaction you began and commit yourself, such as EF Core's `(SqlTransaction)db.Database.CurrentTransaction!.GetDbTransaction()`.
- A write that can't join the transaction throws `InvalidOperationException` instead of happening at once outside it: a publish on [another transport](#topics-on-another-transport) through `ForTopics`, or an enqueue on a Redis job store, inside a `SqlServerTransactionScope`. Send those after the commit, or use the outbox.
- The scope flows into the code you await, like `TransactionScope`: open it in the method that sends, not in a helper it awaits.
- [Outgoing middleware](#outgoing-middleware) runs before the scope sees a write, so the headers it stamps, such as a tenant id, are kept on what the scope stages or holds.
- The [test harness](#testing)'s in-memory transport and job store hold what a scope wrote until it commits, and drop it on a rollback, so a test sees what production does. That needs a scope that knows when it commits: the outbox, or `SqlServerTransactionScope.Begin`; under `new SqlServerTransactionScope(transaction)` they throw.
- The legacy `IMessageBus` never joins: its publishes, such as `HybridCacheClient`'s invalidations, go out at once. For a send that must go out whatever the transaction does, wrap it in `using (TransactionalScope.Suppress())`.

## Middleware

To run code around every handler, such as restoring a tenant, a tracking id or a log scope from a header, register middleware instead of giving each handler a base class. The sending side is [outgoing middleware](#outgoing-middleware), which stamps the header on every send, publish and job enqueue.

```csharp
public sealed class TenantMiddleware(TenantContext tenant) : IMessageMiddleware
{
    public Task InvokeAsync(object message, IMessageContext context, Func<Task> next, CancellationToken ct)
    {
        tenant.TenantId = context.Headers.GetValueOrDefault("tenant-id");
        return next();
    }
}

services.AddScoped<TenantContext>();
services.AddFoundatioMessaging(m => m
    .UseMiddleware<TenantMiddleware>()
    .UseMiddleware(async (message, context, next, ct) =>
    {
        using var scope = logger.BeginScope(new Dictionary<string, object?> { ["tracking.id"] = context.Headers.GetValueOrDefault("tracking-id") });
        await next();
    })
    .AddConsumer<SendReceiptHandler>());
```

- It runs for every handler registered with `AddConsumer` or `AddSubscriber` or subscribed at runtime with `IEventSubscriber.SubscribeAsync`, once per handler and delivery, inside the handler's DI scope: a middleware class is resolved from it (registered as scoped unless you registered it), so the `TenantContext` it sets is the one the handler's constructor gets. Delegate handlers get the same scope through `context.Services`.
- Middleware added first runs outermost, and `next` runs the rest and then the handler.
- It decides the outcome as handler code would: throwing is a failed attempt and is retried, returning without calling `next` skips the handler and completes the message, and `context.DeadLetter(...)` or `context.Retry(...)` settle it that way.
- It also runs around each [`IDeadLetterHandler<T>`](#acting-when-a-message-is-dead-lettered) call, with `context.IsDeadLettering` true and `next` calling the dead-letter handler. The message is dead-lettered whatever the middleware does there: throwing is logged, not calling `next` skips the dead-letter handler, and `DeadLetter` and `Retry` have no effect. A middleware that records messages as processed, for idempotency, should skip one that is being dead-lettered, so a replay of it still runs:

  ```csharp
  public async Task InvokeAsync(object message, IMessageContext context, Func<Task> next, CancellationToken ct)
  {
      if (context.IsDeadLettering)
      {
          await next();
          return;
      }

      if (await processed.ExistsAsync(context.MessageId, ct))
          return;

      await next();
      await processed.AddAsync(context.MessageId, ct);
  }
  ```

- The legacy `IMessageBus` subscribers of `AddLegacyMessageBus()` don't go through it. Jobs have their own, `j.UseMiddleware<T>()` with `IJobMiddleware` (see [durable jobs](./durable-jobs#middleware)); a class may implement both.
- Without middleware a delivery costs nothing extra. Each middleware adds two small allocations per handler call.

### Outgoing middleware

`IOutgoingMiddleware` is the sending side: it runs around every send, publish and job enqueue the app makes, including messages an [outbox](./outbox) stages, and can add headers that the middleware above restores. One registration covers messages and jobs, so the tenant flows from a request into its messages, from a handler into the messages and jobs it starts, and from a job into what it sends:

```csharp
public sealed class TenantContext
{
    public string? TenantId { get; set; }
}

// Restores the tenant on every message and job.
public sealed class TenantMiddleware(TenantContext tenant) : IMessageMiddleware, IJobMiddleware
{
    public Task InvokeAsync(object message, IMessageContext context, Func<Task> next, CancellationToken ct)
    {
        tenant.TenantId = context.Headers.GetValueOrDefault("tenant-id");
        return next();
    }

    public Task InvokeAsync(object? arguments, IJobContext context, Func<Task> next, CancellationToken ct)
    {
        tenant.TenantId = context.Headers.GetValueOrDefault("tenant-id");
        return next();
    }
}

// Stamps it on every send, publish and enqueue.
public sealed class TenantHeaderMiddleware(TenantContext tenant) : IOutgoingMiddleware
{
    public Task InvokeAsync(OutgoingContext context, Func<Task> next, CancellationToken ct)
    {
        if (tenant.TenantId is { } tenantId)
            context.Headers.TryAdd("tenant-id", tenantId);

        return next();
    }
}

services.AddScoped<TenantContext>();
services.AddFoundatioMessaging(m => m
    .UseOutgoingMiddleware<TenantHeaderMiddleware>()   // covers job enqueues too
    .UseMiddleware<TenantMiddleware>()
    .AddConsumer<PlaceOrderHandler>());
services.AddFoundatioJobs(j => j.UseMiddleware<TenantMiddleware>().AddJob<ShipOrderJob>());
```

- It runs in the caller's DI scope, and a middleware class is resolved from it (registered as scoped unless you registered it), so the `TenantContext` it reads is the caller's: the request's when the `IMessageClient` or `IJobClient` was resolved in the request (an injected controller or endpoint parameter), the handler's or job's when a handler or job makes the call, even through a singleton that holds a client, and a new scope otherwise. A delegate, `m.UseOutgoingMiddleware((context, next, ct) => ...)`, reads it from `context.Services`.
- `context.Kind` says whether the call sends, publishes or enqueues; `context.Messages` has the messages (a batch is one call), and `context.JobName` and `context.Arguments` the job. Changes to `context.Headers` apply to every message of the call, or to the job. Names Foundatio sets are rejected, as they are from the caller. `context.GroupKey` is the call's `GroupKey`: set it to group every message by the caller's tenant without each call site passing it, for example for [SQS fair queues](./implementations/aws#messages-and-events) with `context.GroupKey ??= tenant.TenantId` (`??=` keeps a key the caller chose; a batch's `MessageKeys` selector still wins for the messages it gives a key). Jobs have no group key, so setting it on an enqueue throws.
- Middleware added first runs outermost. Throwing fails the call and sends nothing; returning without calling `next` fails it too, with `InvalidOperationException`. Register a type once, on either builder: registering it again, on either, is ignored.
- CRON occurrences, which no caller enqueues, the dispatch of messages an outbox staged (their headers were set when they were staged) and the legacy `IMessageBus` don't go through it. Without outgoing middleware the clients are the singletons and a send costs nothing extra; with it, a client resolved from a scope is a small wrapper made for that scope.

## Reporting progress

A long-running handler can report how far it has got, so it shows in the [monitor](./monitoring) with its progress:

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

- Percent is 0 to 100, or null to keep the last value; anything else throws `ArgumentOutOfRangeException`. A null message keeps the last message too.
- A handler that reports progress shows as active at once, even if it finishes in a few milliseconds. One that doesn't shows after it has run for a second.
- Each report updates the monitor, adds a `progress` event to the handler's trace span and logs at Debug. Events and logs are throttled to about four a second, apart from 100 percent, so calling it in a tight loop is cheap.
- It never calls the transport. The message's lease is renewed automatically while the handler runs, whether or not it reports progress.

`ReportProgressAsync`, `Attempt`, `CorrelationId` and `Headers` come from `IHandlerContext` in the `Foundatio` namespace, which [jobs](./durable-jobs#reporting-progress) share, so a helper that takes an `IHandlerContext` works for both.

## Dead letters

Every queue and durable subscription has a dead-letter queue. Count, inspect and replay it with `IMessageAdmin`, on any transport. The admin names sources by message type, following your routing (`[Message]`, `MapMessage`, the service name), so you don't build the names by hand:

```csharp
var source = admin.GetSubscription<OrderPlaced>();   // this service's subscription; GetSubscription<OrderPlaced>("audit") for another, GetQueue<SendReceipt>() for a queue
IReadOnlyList<MessageSource> mine = admin.GetSources();   // every queue and durable subscription this app's handlers receive from

MessageSourceStats? counts = await admin.GetStatsAsync(source);   // Queued, Delayed, InFlight, DeadLettered, OldestQueuedAt; null where the transport can't tell
MessageSourceAddress? names = await admin.GetAddressAsync(source);   // the broker's names, URLs and ids of its queue, dead-letter queue and topic (SQS); null where the transport doesn't report them
IReadOnlyList<DeadLetterMessage> failed = await admin.PeekDeadLettersAsync(source);   // Reason, MessageType, Message (deserialized), Headers
var nextPage = await admin.PeekDeadLettersAsync(source, skip: 20, max: 20);
int replayed = await admin.ReplayDeadLettersAsync(source);   // all of them, back to that queue or subscription only; pass max: to limit
bool found = await admin.ReplayDeadLetterAsync(source, failed[0].MessageId);   // just the one you fixed
await admin.DeleteDeadLetterAsync(source, poisonMessageId);   // drop one that should never run
await admin.PurgeDeadLettersAsync(source);
await admin.DeleteAsync(MessageSource.Subscription("orders.order-placed", "retired-service"));   // stop collecting copies for a removed service
```

To export these counts as metrics for dashboards and autoscalers, add `AddBacklogMetrics()`; see [Scaling on the backlog](./monitoring#scaling-on-the-backlog).

Replayed messages keep their id, body and headers and are handled as new deliveries; the dead-letter reason, delay and expiry are dropped.

Peeking receives the messages and releases them, so a page after `skip` costs `skip + max` receives, and pages keep the dead-letter queue's order on every transport but SQS, where they may overlap. `ReplayDeadLetterAsync` and `DeleteDeadLetterAsync` look through up to 10,000 dead letters for the id and return false when it isn't there. Kafka records progress by offset and can't remove one message from the middle of a topic, so on Kafka they throw `MessageBusException`; replay or purge the whole dead-letter queue instead.

### Acting when a message is dead-lettered

To act once when a message finally fails, for example to mark the batch it was submitting as failed, implement `IDeadLetterHandler<T>` on the handler class too. Foundatio calls it whatever sent the message to the dead-letter queue, so the handler doesn't compare `context.Attempt` with its retry policy:

```csharp
public sealed class SubmitBatchHandler(BatchService batches) : IMessageHandler<SubmitBatch>, IDeadLetterHandler<SubmitBatch>
{
    public Task HandleAsync(SubmitBatch message, IMessageContext context, CancellationToken ct) => batches.SubmitAsync(message.BatchId, ct);

    public Task OnDeadLetteredAsync(SubmitBatch message, IMessageContext context, string reason, Exception? exception, CancellationToken ct)
        => batches.MarkFailedAsync(message.BatchId, reason, ct);
}
```

- It runs when attempts run out, when the exception is one the policy doesn't retry (`DoNotRetry<T>()`), when the retry policy throws, and when a handler calls `context.DeadLetter(...)`, or `context.Retry(...)` on the last attempt (`exception` is then null, and for a retry the reason is "Retry requested"). It also runs, with a null `exception` and without `HandleAsync` running, for a message delivered so often that its handler most likely [crashes the process](#handling-outcomes). It doesn't run on a retry, or when shutdown or a lost lease interrupts the last attempt, since the message is delivered again; checking `context.Attempt` yourself gets those cases wrong.
- It doesn't run when no handler ran: a body that can't be deserialized, or a type no handler on a queue takes. Those are logged as errors, counted in `foundatio.messaging.dead_lettered` (see [monitoring](./monitoring)) and kept in the dead-letter queue.
- It runs just before the message moves to the dead-letter queue, on a new handler instance from a new scope. A crash in between runs it again on the redelivery, so make it idempotent. If it throws, the error is logged and the message is dead-lettered anyway.
- On a shared subscription it runs for each handler of the delivery that implements it; on an instance subscription, whose failed messages are dropped, too.
- [Middleware](#middleware) runs around it, in its scope, as around `HandleAsync`, so the tenant or tracking id it sets up is set here too. `context.IsDeadLettering` is true meanwhile.
- Registering a handler that implements `IDeadLetterHandler<T>` for a type it doesn't handle throws.

Dead-lettering is at least once, like delivery: on transports that move a message by copying it to the dead-letter queue and then removing the original (RabbitMQ, SQS and Kafka), a connection or lease lost in between delivers the original again, and it can be dead-lettered a second time. A dead-letter queue may then hold two entries with the same message id, which a replay sends twice; replayed handlers should be idempotent too.

## Options when sending

`SendAsync` and `PublishAsync` return the message id: `MessageId` when you set it, otherwise the generated one. The handler sees the same id in `context.MessageId`.

```csharp
string messageId = await messages.SendAsync(new SendReceipt(1, "a@b.com"), new SendOptions
{
    Delay = TimeSpan.FromMinutes(10),   // or DeliverAt, not both
    TimeToLive = TimeSpan.FromHours(1), // discard if not handled by then
    GroupKey = "customer-42",           // ordered delivery where the transport supports it (ids and keys: up to 128 characters)
    DeduplicationId = "receipt-1",      // dropped if seen recently, where the transport supports it
    CorrelationId = "order-1",          // defaults to the message or job being handled
    MessageId = "receipt-1",            // your own id, which handlers see as context.MessageId; generated otherwise
});
```

Application `Headers` can't reuse a name in `KnownHeaders` (`correlation-id`, `sent-at` and the others Foundatio writes); sending one throws `ArgumentException`.

Delays longer than the transport supports are handled automatically for sends. A publish delay beyond the transport's `MaxPublishDelay` throws, because re-sending it would deliver duplicates to every subscriber; send a command or schedule a job instead. A message larger than the transport allows throws `MessageTooLargeException` before anything is sent. `SendBatchAsync` and `PublishBatchAsync` send many messages in as few broker calls as possible.

### Batches

`SendBatchAsync` and `PublishBatchAsync` return the message ids in the order of the messages. `SendOptions.MessageId` and `DeduplicationId` name one message, so a batch rejects them; pass a selector instead to give each message its own ids and group key:

```csharp
IReadOnlyList<string> ids = await messages.SendBatchAsync(receipts, r => new MessageKeys
{
    MessageId = $"receipt-{r.OrderId}",
    DeduplicationId = $"receipt-{r.OrderId}",
    GroupKey = $"customer-{r.CustomerId}",   // null falls back to SendOptions.GroupKey
});
```

A batch that throws may have been partly sent: the messages before the failure are on their way. Sending the batch again delivers those twice unless each message keeps its id across the retry, as above; on a transport that deduplicates (Redis, SQS FIFO, Service Bus with duplicate detection), the `DeduplicationId` then drops the copies, and elsewhere handlers see the repeated `MessageId`.

`GroupKey` and `DeduplicationId` only guarantee something on transports that declare `OrderedGroups` and `Deduplication` in their `TransportCapabilities`. On other transports the message is still sent, and Foundatio logs a warning once per message type:

- Without ordered groups, messages of one group may be handled concurrently and out of order. A transport that declares `FairGroups` uses the key of a send to a queue to share the queue's receivers fairly between groups instead, so one tenant's burst doesn't delay the others: SQS standard queues send it as the `MessageGroupId` of [fair queues](https://docs.aws.amazon.com/AWSSimpleQueueService/latest/SQSDeveloperGuide/sqs-fair-queues.html). Such a send doesn't warn (the process notes once, at Information, that groups aren't ordered there); a publish with a key still does, since SNS standard topics drop it.
- Without deduplication (Kafka, RabbitMQ and SQS standard queues), a repeated `DeduplicationId` is delivered again.

To throw `MessageBusException` instead of sending, set `m.Configure(o => o.RequireTransportCapabilities = true)`.

With `GroupKey` on a transport that orders groups, messages of one group are handled one at a time, in order. When one is retried, the group's later messages wait for it, and each of them counts that as a delivery attempt. On SQS FIFO, a long-delayed message at the head of a group also adds an attempt to the messages behind it for about every 11 hours of its delay.

## Message names and routing

A message's name identifies it on the wire. By default it is the type's full name; set a stable one with `[Message("orders.order-placed")]` or `m.MapMessage<OrderPlaced>("orders.order-placed")`. By default a command goes to a queue, and an event to a topic, named after the message. Several types can share a topic:

```csharp
[Message("orders.shipped", Topic = "orders")] public record OrderShipped(int OrderId);
[Message("orders.cancelled", Topic = "orders")] public record OrderCancelled(int OrderId);
```

A command goes to its own queue the same way: `[Message("orders.send-receipt", Queue = "orders.commands")]`, or `m.MapMessage<SendReceipt>("orders.send-receipt", queue: "orders.commands")`. A `MessageSource` for [dead letters](#dead-letters) and stats takes those names: `MessageSource.Queue` takes the queue name, which is the message name unless you set one, and `MessageSource.Subscription` takes the topic and the subscription name (the service name unless the subscriber sets `SubscriptionOptions.Name`).

A subscriber ignores types on its topic that it has no handler for. A handler for a base type or interface also receives derived types:

- **Derived types in the base type's assembly** arrive as themselves, with all their fields, even from another service. At startup Foundatio learns every concrete type in the assembly of each handled type, so keep events next to their base type in a contracts assembly both services share. A type whose name another type already has, such as one you mapped explicitly, is left out.
- **Derived types this service can't load,** defined only in the publisher, arrive as the most derived concrete base type the handler accepts, without the fields that type lacks.
- **When every base type the handler accepts is abstract or an interface,** there is nothing to deserialize such a message as. On a topic the handler misses it, and Foundatio logs a warning once per type; on a queue it is retried, then dead-lettered. Move the type into the base type's assembly, or map a concrete type to its name with `MapMessage<T>("name")`.

### Naming conventions

The default name is the type's full name, so moving a class to another namespace renames its queue and strands the messages waiting in it. To name every type by one rule instead of one attribute or `MapMessage` per type, set conventions:

```csharp
m.UseMessageConventions(c =>
{
    c.Name = type => $"{ModuleOf(type)}.{Kebab(type.Name)}";   // orders.place-order
    c.Queue = type => type.Namespace!.EndsWith(".Billing") ? "billing.commands" : null;
});
```

A convention fills only what a type leaves unset: `MapMessage` wins, then `[Message]`, then the convention, then the default. Returning null leaves that type to the next rule. `Topic` works like `Queue`, and `Kind` declares [commands and events](#send-or-publish). A convention runs once per type, so it may use reflection; it must give the same answer in every service that shares the type, so put it in shared code. A name that isn't valid fails at startup for handled types, and on the first send of others. Jobs have the same with [`UseJobConventions`](./durable-jobs#naming-jobs).

## Registering handlers found by reflection

`AddConsumer`, `AddSubscriber`, `MapMessage` and `ProvisionSubscription` each have a `Type` overload, for handlers and message types an app finds by scanning its assemblies, and so do `IMessageAdmin.GetQueue` and `GetSubscription` and the backlog metrics' `AddQueue` and `AddSubscription`:

```csharp
foreach (var handler in catalog.Consumers)
    m.AddConsumer(handler, new HandlerOptions { MaxConcurrency = 4 });
foreach (var handler in catalog.Subscribers)
    m.AddSubscriber(handler);
```

They take the same options and throw the same errors as the generic ones, and also reject what the generic constraints would: a value type, an open generic type, or a handler that isn't a class.

### Choosing which handlers a process runs

To run the same app as a web process that only sends and workers that each run a group of handlers, register every handler in every process and let `RunHandlersWhere` pick when the host starts:

```csharp
m.AddConsumer<SendReceiptHandler>()
 .AddConsumer<ExportReportHandler>()
 .AddSubscriber<InvalidateLocalCache>(new SubscriptionOptions { Scope = SubscriptionScope.Instance })
 .RunHandlersWhere((sp, handler) => handler.Scope == SubscriptionScope.Instance
     || sp.GetRequiredService<IOptions<WorkerOptions>>().Value.Groups.Contains(GroupOf(handler.HandlerType)));
```

The predicate runs once per handler when the host starts, with the app's services, so it can read options and configuration that a test host or `WebApplicationFactory` adds after `AddFoundatioMessaging` runs; reading configuration while registering services would miss them. `handler.HandlerType` is null for a delegate handler, `handler.HandlerKind` says whether it is a consumer or a subscriber, and `handler.Scope` is a subscriber's scope (null for a consumer), so instance subscribers such as a local cache invalidation can run in every process. Each call adds a condition, and a handler runs when all of them allow it.

::: warning Split by queue or subscription, not by handler
Handlers that share a queue or a durable subscription share each delivery: two subscribers of one event in one service share the subscription `<topic>/<service>`, and consumers of message types routed to one queue share it. Each delivery goes to one process, so if one process ran only some of them, the others would miss what it receives. The host fails to start when `RunHandlersWhere` runs some of a source's handlers and leaves out others, naming both. Run them in the same processes, or give a group its own `SubscriptionOptions.Name` (a subscriber) or its own queue (`[Message(Queue = ...)]` or `MapMessage`, a consumer). Instance subscriptions are never split: every process gets every copy.
:::

A handler left out opens no queue or subscription, and its message type stays known: this process sends and publishes it as usual, and the send/publish mix-up warning still knows how it is handled. A left-out consumer's options factory never runs. A subscriber's runs before the predicates, which see the scope it returns; if it throws in a process that leaves the subscriber out (for example because it needs a service only workers register), the error is ignored and that subscriber's subscription isn't checked for the split above. `MessagingStatus`, `IMessageAdmin.GetSources()` and the test harness see only the handlers that run, while in a process that runs none of them [`AddBacklogMetrics`](./monitoring#scaling-on-the-backlog) also counts the queues and durable subscriptions of the handlers left out, so a web process can report the backlog its workers drain. At startup the host logs at Information which handlers were left out, or that it runs none of them. Jobs and CRON schedules have the same with [`RunJobsWhere`](./durable-jobs#choosing-which-jobs-and-schedules-a-process-runs).

## Testing

Unit test a handler with `TestMessageContext`. It records the outcome the handler chose and the progress it reported:

```csharp
using Foundatio.Testing;                // TestMessageContext, AddFoundatioTestHarness, FoundatioTestHarness

var context = new TestMessageContext();
await new SendReceiptHandler(fakeEmail).HandleAsync(new SendReceipt(1, "a@b.com"), context, CancellationToken.None);
Assert.Null(context.DeadLetterReason);
Assert.Empty(context.ProgressReports);   // every report, in order; Progress and ProgressMessage hold the last values
```

To test your real registrations end to end, add `AddFoundatioTestHarness()` (namespace `Foundatio.Testing`), before or after them. It runs your messaging and jobs on an in-memory transport and job store and records what happens, so a test acts, waits for the outcome and asserts, with no sleeps. It owns the transport and store whatever the order: a `UseRedis()`, `UseSqs()` or `UseTransport()` call, yours or a provider's, is ignored while the harness is registered, so a test never reaches a real broker. The app needs only the `Foundatio` package for this; the `Foundatio.TestHarness` package holds the conformance suites for transport authors.

```csharp
var builder = Host.CreateApplicationBuilder();
builder.Services.AddOrdersApp();               // your AddFoundatioMessaging and AddFoundatioJobs calls
builder.Services.AddFoundatioTestHarness(o => o.RetryDelay = TimeSpan.FromMilliseconds(10));
using var host = builder.Build();
await host.StartAsync();
var harness = host.Services.GetRequiredService<FoundatioTestHarness>();
var messages = host.Services.GetRequiredService<IMessageClient>();

await messages.PublishAsync(new OrderPlaced(1, "a@b.com"));
await harness.WaitForIdleAsync();

Assert.Equal(1, Assert.Single(harness.Sent<SendReceipt>()).OrderId);
Assert.All(harness.HandledMessages, m => Assert.Equal(MessageOutcome.Completed, m.Outcome));

await messages.SendAsync(new SendReceipt(2, "bounce@b.com"));
var deadLetter = Assert.Single(await harness.WaitForDeadLetteredAsync<SendReceipt>());
Assert.Equal(5, deadLetter.Attempt);           // the default policy's attempts, 10 ms apart
```

- `SentMessages`, `PublishedMessages` and `HandledMessages` record each message with its id, correlation id, attempt and headers. Deliveries also record how they ended (`Completed`, `Retried`, `DeadLettered`, `Skipped`, `Expired` or `Released`), the error, the handlers that ran to completion (`Handlers`), and the last `Progress` and `ProgressMessage` the handler reported. `Sent<T>()` and `Published<T>()` return the messages themselves. A legacy `IMessageBus` publish of a type messaging knows is recorded at each topic it is sent to: its type's topic, and the legacy bus's (`topic:messages`) unless the type is in `MigratedMessageTypes`; `Published<T>()` returns it once.
- `WaitForHandledAsync<T>(count)` and `WaitForDeadLetteredAsync<T>(count)` return the deliveries once there are enough. They count deliveries of `T` to each queue or subscription, so two handlers that share a subscription count once; `WaitForHandledByAsync<THandler>(count)` and `HandledBy<THandler>()` count one handler's. On timeout (30 seconds by default) the exception says what happened instead, including "did you mean `PublishAsync`?" when an event was sent to its subscribers.
- `WaitForIdleAsync()` waits until no message is waiting for or being handled by your handlers, and no job is queued or running. Messages sent to queues your app does not consume, such as another service's commands, are ignored. While processing is [paused](#running-work-step-by-step), it runs the work until the app is idle and pauses again, so a base class shared by paused and running tests can call it either way.
- `Reset()` forgets everything recorded, so counts and waits start again. When tests share a host, call `WaitForIdleAsync()` and then `Reset()` at the start of each test.

To make a send or publish fail in a test, write a `MessageClientDecorator` that overrides only that call (the other calls and overloads pass through), and register it with `DecorateClient`, so your handlers and endpoints get it when they resolve `IMessageClient`:

```csharp
sealed class FailFirstPublish(IMessageClient inner) : MessageClientDecorator(inner)
{
    private int _publishes;

    public override Task<string> PublishAsync<T>(T message, PublishOptions? options = null, CancellationToken cancellationToken = default)
        => Interlocked.Increment(ref _publishes) == 1
            ? Task.FromException<string>(new InvalidOperationException("Simulated failure"))
            : base.PublishAsync(message, options, cancellationToken);
}

builder.Services.AddFoundatioMessaging(m => m.DecorateClient<FailFirstPublish>());   // or m.DecorateClient(inner => new FailFirstPublish(inner))
```

`DecorateClient<T>()` creates the decorator once, with the client it wraps and any other constructor arguments from the root service provider, so it can't take scoped services; each call wraps the client the calls before it made. The harness records what reaches the inner client, so the failed publish isn't recorded. The legacy `IMessageBus` doesn't go through the decorator. To change what every send carries, such as a header, use [outgoing middleware](#outgoing-middleware) instead: it runs in the caller's scope and covers job enqueues too.

### Clocks and retries

The harness runs messaging, jobs, its transport and its store on the system clock, whatever `TimeProvider` your app registers, so a test that moves the app's clock doesn't leave messages leased or retries waiting for the time it moved. Waits always use real time.

- `o.RetryDelay` replaces the delay of every retry policy: the defaults and each handler's and job's own, and the delay a handler asks for with `context.Retry(delay)`, so a retried message or job runs again after that delay instead of its production backoff. Attempts and `ShouldRetry` are kept.
- `o.TimeProvider = fakeTimeProvider` runs them on a clock the test moves instead: advance it to make delayed messages, delayed jobs and retries due.
- Outside the harness, `MessagingOptions.TimeProvider` and `JobsOptions.TimeProvider` (set with `m.Configure(...)` and `j.Configure(...)`) do the same for the app: they default to the registered `TimeProvider`.

### Running work step by step

With processing paused, messages and jobs wait until the test runs them, so it can check what is queued before it is handled, and run a pipeline one step at a time. The work runs through the real dispatcher and worker, so retries, dead letters and settlement behave as in production. `ProcessNextAsync<T>()` replaces calling a legacy job's `RunAsync()` in a test, and `ProcessPendingAsync<T>()` its `RunUntilEmptyAsync()`.

```csharp
builder.Services.AddFoundatioTestHarness(o =>
{
    o.StartPaused = true;                // or call harness.PauseProcessingAsync() later
    o.RetryDelay = TimeSpan.Zero;        // retries and dead letters run within one ProcessPendingAsync call
});

await messages.PublishAsync(new OrderPlaced(1, "a@b.com"));
Assert.Empty(harness.HandledMessages);   // queued, not handled yet

var placed = await harness.ProcessPendingAsync<OrderPlaced>();        // only OrderPlaced's subscription
Assert.Single(harness.Sent<SendReceipt>());                          // sent, still waiting

await harness.ProcessPendingAsync<SendReceipt>();                     // the receipt queue
var rest = await harness.ProcessPendingAsync();                       // everything else that is due, jobs included
Assert.Equal(JobState.Succeeded, Assert.Single(rest.JobRuns).State);
```

- `ProcessPendingAsync()` runs what is due until nothing is left, including what the handlers send and enqueue, and returns the deliveries and job runs it saw. `ProcessPendingAsync<T>()` runs only the queues and subscriptions that deliver `T` to your handlers (everything due in them), and the jobs that take `T` as arguments or are the job class `T`; what they send elsewhere stays pending.
- `ProcessNextAsync<T>()` runs one delivery or job run of that scope, `ProcessNextAsync<T>(3)` up to three, and `ProcessNextAsync()` the next one from anywhere. What they send back to the same queue, and retries, wait for the next call, so a test can assert after each step:

  ```csharp
  await messages.SendAsync(new ImportBatch([1, 2]));                 // the handler sends each item back as its own batch
  await harness.ProcessNextAsync<ImportBatch>();                       // one delivery: the batch
  Assert.Equal(3, harness.Sent<ImportBatch>().Count);                  // the two items wait
  await harness.ProcessNextAsync<ImportBatch>();                       // item 1
  await harness.ProcessNextAsync<ImportBatch>();                       // item 2
  ```

  With `RetryDelay = TimeSpan.Zero`, each retry is the next step, and the last one dead-letters it. A step counts handler runs: a message of an ordered group that is handed back unstarted, because an earlier one of its group failed, isn't a step and isn't recorded. It throws unless processing is paused.
- Delayed messages and jobs, and retries waiting out their delay, are not due: set `RetryDelay`, or advance a fake `TimeProvider`, then call it again.
- While paused, receivers stay open, so subscriptions, instance subscriptions included, keep receiving what is published. `WaitForIdleAsync()` runs everything, delayed work and retries included, until the app is idle, then pauses again. `ResumeProcessing()` lets everything run on its own again.
- Pausing holds your handlers and jobs only. `IMessageAdmin` still peeks and replays dead letters, and `AddLegacyMessageBus()` subscribers (`IMessageBus.SubscribeAsync`, which `HybridCacheClient` uses) keep running. Steps don't count their deliveries, but `WaitForIdleAsync()`, `ProcessPendingAsync()` and `ProcessNextAsync()` wait for them, so a test that publishes on `IMessageBus` sees its subscribers finish.

### Several hosts on one transport

To test several instances of an app, or several services, against one broker, give each host's harness the same transport and store. Each harness records what its host does:

```csharp
await using var transport = new InMemoryMessageTransport();
var store = new InMemoryJobStore();
// for each host
builder.Services.AddFoundatioTestHarness(o => { o.Transport = transport; o.JobStore = store; });
```

You create and dispose them, and the transport keeps its own clock. Pausing isn't supported on a shared transport, because it would pause every host.

- Each harness's `WaitForIdleAsync()` waits for its own host: its handlers, and the jobs it registers. On a shared store, a job that nothing in the host runs is left to the host that does, so a producer-only host, like a web pod that enqueues a job a worker service runs, can wait for its messages; the job stays queued. On a store of its own, the timeout names that job instead, since nothing would ever run it. So on a shared store, a job no host runs (an `AddJob` missing everywhere) doesn't time the wait out, and the test fails later on an assertion; wait for a job the test needs with `WaitForJobAsync<TJob>()`, whose timeout names it.
- To wait for every host at once, call `await transport.WaitUntilIdleAsync(timeout)`: it returns false if a queue or subscription still holds a waiting or in-flight message after `timeout`. It ignores jobs, but not queues: a message sent to a queue no host consumes keeps it waiting, so use it when the hosts consume everything they send.

### Test against your production transport's guarantees

The harness's in-memory transport supports everything: ordered groups, deduplication, unlimited delays and any message size. Give it your production transport's capabilities so a test sees what production would do:

```csharp
builder.Services.AddFoundatioTestHarness(o => o.TransportCapabilities = new TransportCapabilities
{
    // Like an SQS standard queue: no ordered groups or deduplication, and its limits
    MaxDelay = TimeSpan.FromDays(13),
    MaxPublishDelay = TimeSpan.FromDays(13),
    MaxRetryDelay = TimeSpan.FromHours(12),
    MaxMessageSize = 256 * 1024
});
```

A group's messages then run concurrently and out of order, a repeated `DeduplicationId` is delivered again, and an oversized message throws `MessageTooLargeException`. Outside the harness, `new InMemoryMessageTransport(capabilities)` does the same.

### Catching mistakes at startup

Handler and job classes are registered in DI as scoped services (unless you register them yourself), so with `ValidateOnBuild`, which `Host.CreateApplicationBuilder()` and `WebApplication` turn on in Development, building the host fails when a handler or job needs a service that isn't registered, naming both.

Jobs are recorded too; see [testing jobs](./durable-jobs#testing).

## Health checks

`builder.Services.AddHealthChecks().AddFoundatioMessaging()`, which ships in the Foundatio package, reports each source your handlers receive from. Receive errors, and dead letters the transport refuses, report Degraded while they are retried; a processor that stopped, or one whose errors have lasted 5 minutes, reports Unhealthy. A send or publish that throws reports Degraded (never worse) until the next succeeds, so a process that only sends reports a broker it can't reach too. A receiver that fails five times in a row, or that its transport reports dead, is replaced at once; the failed one is closed after its in-flight messages finish (up to `ShutdownTimeout`). The host fails to start if you add the check without `AddFoundatioMessaging`.

Errors that last minutes are almost always a broker outage, and restarting the process does not fix one. Use the check for readiness, so an instance stops taking traffic until it can process again:

```csharp
builder.Services.AddHealthChecks().AddFoundatioMessaging(tags: ["ready"]);
app.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = check => check.Tags.Contains("ready") });
```

If a liveness probe uses it, pass `failureStatus: HealthStatus.Degraded`, so an outage doesn't restart every instance. See [health checks](./durable-jobs#health-checks) for the jobs check and the states each check reports.

## Existing code using `IMessageBus`

`m.AddLegacyMessageBus()` provides the original `IMessageBus` on the configured transport, so `HybridCacheClient`, `CacheLockProvider` and your existing subscribers keep working with the same semantics: each process handles messages one at a time in arrival order, never calls a subscriber concurrently with itself, and runs a message's subscribers concurrently. It receives up to 100 messages at a time (the transport's batch limit when lower) and completes each one while the next is handled. It doesn't talk to the original buses, such as `RedisMessageBus`, so switch every process that shares a bus in the same deployment. See [Moving IMessageBus to the new transport](./migrating-to-messaging#moving-imessagebus-to-the-new-transport).

For a message type messaging knows (mapped, marked with `[Message]`, or handled by a registered handler), the legacy bus and `IMessageClient` reach each other's subscribers: an `IMessageBus.PublishAsync` reaches `AddSubscriber` handlers, and an `IMessageClient.PublishAsync` reaches `IMessageBus.SubscribeAsync` subscribers, each once. See [Mixing IMessageBus and IMessageClient](./migrating-to-messaging#mixing-imessagebus-and-imessageclient).
