# Foundatio.RabbitMQ

Foundatio provides RabbitMQ messaging for pub/sub with durable delivery. [View source on GitHub →](https://github.com/FoundatioFx/Foundatio.RabbitMQ)

## Overview

| Implementation | Interface | Package |
|----------------|-----------|---------|
| `RabbitMQMessageBus` | `IMessageBus` | Foundatio.RabbitMQ |

## Installation

```bash
dotnet add package Foundatio.RabbitMQ
```

## Usage

```csharp
using Foundatio.Messaging;

await using var messageBus = new RabbitMQMessageBus(o => o
    .ConnectionString("amqp://guest:guest@localhost:5672")
    .Topic("events"));

var received = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
await messageBus.SubscribeAsync<OrderCreated>(order => received.TrySetResult(order.OrderId));

await messageBus.PublishAsync(new OrderCreated(123));
var orderId = await received.Task.WaitAsync(TimeSpan.FromSeconds(10));
Console.WriteLine($"Order created: {orderId}");

public sealed record OrderCreated(int OrderId);
```

The callback receives an options builder. This console example waits for the message before it exits; in a service, keep the bus alive for as long as the subscription is needed.

## Configuration

| Option | Type | Required | Default | Description |
|--------|------|----------|---------|-------------|
| `ConnectionString` | `string` | ✅ | | RabbitMQ connection string |
| `Hosts` | `IList<string>` | | | Replaces the host in `ConnectionString` (see below) |
| `IsDurable` | `bool` | | `true` | Durable messages |
| `SubscriptionQueueName` | `string` | | | Queue name; empty uses a server-named queue |
| `IsSubscriptionQueueExclusive` | `bool` | | `true` | Queue is exclusive to this connection |
| `SubscriptionQueueAutoDelete` | `bool` | | `true` | Queue is deleted when its consumer disconnects |
| `AcknowledgementStrategy` | `AcknowledgementStrategy` | | `FireAndForget` | `FireAndForget` acknowledges on delivery; `Automatic` acknowledges after the handler succeeds |
| `DeliveryLimit` | `long` | | `2` | Redeliveries after the first attempt (`2` = up to 3 attempts); requires `AcknowledgementStrategy.Automatic` |
| `PrefetchCount` | `ushort` | | `0` | Consumer prefetch count |

For additional options, see [RabbitMQMessageBusOptions source](https://github.com/FoundatioFx/Foundatio.RabbitMQ/blob/main/src/Foundatio.RabbitMQ/Messaging/RabbitMQMessageBusOptions.cs).

## Multiple hosts and TLS

```csharp
var messageBus = new RabbitMQMessageBus(o => o
    .ConnectionString("amqps://user:password@broker-a.example")
    .Hosts("broker-a.example", "broker-b.example:5671")
    .Topic("events"));
```

- `Hosts` replaces the host in the connection string; credentials and virtual host still come from the connection string.
- An entry without a port uses 5671 for `amqps` and 5672 for `amqp`.
- With `amqps`, each host name must match that server's certificate.

## Delayed message delivery

You can schedule delivery using `DeliveryDelay` on publish options (see the [messaging guide](/guide/messaging)).

**Behavior depends on the broker and the deprecated plugin:**

1. **RabbitMQ before 4.3 with the plugin installed** — If [`rabbitmq_delayed_message_exchange`](https://github.com/rabbitmq/rabbitmq-delayed-message-exchange/) is present, Foundatio uses it and logs a deprecation warning at startup. The plugin is archived and will not work on RabbitMQ 4.3 and later.
2. **RabbitMQ before 4.3 without the plugin** — Delayed sends fall back to the in-memory scheduler in `MessageBusBase`. **Not durable** across process restarts. RabbitMQ 3.12 is an exception: without the plugin, every publish currently fails there, not only delayed ones ([fix in progress](https://github.com/FoundatioFx/Foundatio.RabbitMQ/pull/139)). Install the plugin or use a newer broker.
3. **RabbitMQ 4.3 and later** — The delayed-exchange probe is skipped (the plugin is incompatible). The same in-memory fallback applies automatically.

For durable delayed delivery on newer brokers, plan a migration (for example TTL + dead-letter exchanges or an external scheduler). See the [Foundatio.RabbitMQ README](https://github.com/FoundatioFx/Foundatio.RabbitMQ/blob/main/README.md) for the full note.

## Next Steps

- [Quorum Queue Migration](/guide/implementations/rabbitmq-quorum-migration) - Migrate from classic to quorum queues
- [Messaging Guide](/guide/messaging) - Pub/sub patterns and best practices
- [Serialization](/guide/serialization) - Configure serialization
