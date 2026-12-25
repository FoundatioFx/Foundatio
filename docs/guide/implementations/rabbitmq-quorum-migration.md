# Quorum Queue Migration

This guide covers migrating from classic queues to [quorum queues](https://www.rabbitmq.com/docs/quorum-queues) when using `Foundatio.RabbitMQ`.

## Why Migrate?

Quorum queues provide:

- **Replication** across cluster nodes via Raft consensus
- **Automatic failover** when a node goes down (majority must survive)
- **Poison message protection** with built-in delivery limits
- **No data loss** during rolling upgrades (with majority available)
- **Native delayed retries** (4.3+): Linear backoff without the delayed message exchange plugin

Classic queues are single-node: if that node goes down, the queue is unavailable until it recovers.

## Enabling Quorum Queues

```csharp
var messageBus = new RabbitMQMessageBus(o => o
    .ConnectionString("amqp://guest:guest@localhost:5672")
    .Topic("my-events")
    .SubscriptionQueueName("my-events-worker") // quorum queues must be named
    .AcknowledgementStrategy(AcknowledgementStrategy.Automatic)
    .UseQuorumQueues()       // sets x-queue-type=quorum
    .DeliveryLimit(5));      // redeliveries after the first attempt
```

`UseQuorumQueues()` automatically:

- Sets `x-queue-type = "quorum"` in queue arguments
- Disables `autoDelete` and `exclusive` (incompatible with quorum queues)
- Sets `x-delivery-limit` from `DeliveryLimit`; without a dead letter exchange the broker drops messages past the limit

Quorum queues cannot be server-named, so always set `SubscriptionQueueName`. Failed messages are only redelivered with `AcknowledgementStrategy.Automatic`.

## Migration Challenge

You **cannot** change an existing classic queue to quorum in-place. RabbitMQ returns `PRECONDITION_FAILED` (406) when declaring an existing queue with a different `x-queue-type`.

## Migration Approaches

### 1. Delete and Recreate (Simplest)

Best for queues that can tolerate brief downtime and message loss.

```bash
# 1. Stop all consumers
# 2. Drain or discard remaining messages
rabbitmqctl delete_queue my-queue
# 3. Redeploy with UseQuorumQueues()
# 4. Start consumers
```

### 2. New Queue Name

Best when you can coordinate a deployment that changes the subscription queue name. The topic (exchange) stays the same.

```csharp
// Before
o.Topic("process-events")
 .SubscriptionQueueName("process-events-worker");

// After - new queue name, quorum type
o.Topic("process-events")
 .SubscriptionQueueName("process-events-worker-v2")
 .UseQuorumQueues();
```

Use the [Shovel plugin](https://www.rabbitmq.com/docs/shovel) to drain remaining messages from the old queue into the new one.

### 3. Server-Side Default Queue Type

Set the default queue type for a virtual host so queues declared without a type are quorum:

```bash
rabbitmqctl update_vhost_metadata my-vhost --default-queue-type quorum
```

::: warning
This only affects **new** queues. Existing classic queues are unchanged. Foundatio.RabbitMQ only applies its quorum queue handling when `UseQuorumQueues()` is set, so still call it.
:::

### 4. Relaxed Property Equivalence

RabbitMQ 4.x supports suppressing type-mismatch errors during migration:

```ini
# rabbitmq.conf
quorum_queue.property_equivalence.relaxed_checks_on_redeclaration = true
```

This allows a client that still declares `x-queue-type=classic` to redeclare a queue that is already quorum without error - but it does **not** convert the queue. It only suppresses the error to allow gradual rollout.

### 5. Blue-Green Deployment

For zero-downtime migration of critical queues:

1. Create a new vhost with `default_queue_type = quorum`
2. Set up [Federation](https://www.rabbitmq.com/docs/federation) from old vhost to new
3. Deploy consumers against the new vhost
4. Deploy publishers against the new vhost
5. Decommission old vhost after draining

## Incompatible Features

These classic queue features are **not available** on quorum queues:

| Feature | Alternative |
|---------|-------------|
| `exclusive = true` | Not supported; use unique queue names + TTL |
| `autoDelete = true` | Not supported; use `x-expires` for idle cleanup |
| `x-queue-mode: lazy` | Quorum queues are always lazy (memory-optimized) by default |
| `x-max-priority` (classic) | Not supported; do not combine `UseMessagePriority()` with `UseQuorumQueues()`. Quorum queues have built-in priorities (2 levels before RabbitMQ 4.3, 32 on 4.3+) |
| Global QoS | Use per-consumer QoS only |

## Recommended Configuration

```csharp
var messageBus = new RabbitMQMessageBus(o => o
    .ConnectionString("amqp://guest:guest@node1:5672")
    .Hosts("node1", "node2", "node3")
    .Topic("my-events")
    .SubscriptionQueueName("my-events-worker")
    .AcknowledgementStrategy(AcknowledgementStrategy.Automatic)
    .UseQuorumQueues()
    .DeliveryLimit(5)
    .PrefetchCount(20)
    .PublisherConfirmsEnabled(true)
    .RequestedHeartbeat(TimeSpan.FromSeconds(30))
    .DeadLetterExchange("dlx"));
```

Key points:

- **Multiple hosts**: Always provide all cluster nodes via `Hosts` for failover
- **Publisher confirms**: Essential for guaranteed delivery with quorum queues
- **Heartbeat**: Tune for your network (too low = false positives, too high = slow detection)
- **Dead letter exchange**: Route poison messages instead of dropping them

## Consumer Timeout

Quorum queues on RabbitMQ 4.3+ evaluate consumer timeouts (default 30 min). If your handlers are slow, increase the timeout via broker config:

```ini
# rabbitmq.conf
consumer_timeout = 3600000
```

## Verification

After migration, verify quorum queue status:

```bash
# Check queue type and replicas
rabbitmqctl list_queues name type members online

# Verify quorum is healthy
rabbitmqctl list_queues name type leader members
```

## Next Steps

- [RabbitMQ Implementation](/guide/implementations/rabbitmq) - Full configuration reference
- [Messaging Guide](/guide/messaging) - Pub/sub patterns and best practices
- [RabbitMQ Quorum Queue Documentation](https://www.rabbitmq.com/docs/quorum-queues) - Official reference
