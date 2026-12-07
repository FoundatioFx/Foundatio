# Foundatio.AWS

Foundatio provides AWS implementations for file storage, queuing, and messaging using Amazon S3, Amazon SQS, and Amazon SNS. [View source on GitHub →](https://github.com/FoundatioFx/Foundatio/tree/main/src/Foundatio.AWS)

## Overview

| Implementation | Interface | Package |
|----------------|-----------|---------|
| `S3FileStorage` | `IFileStorage` | Foundatio.AWS |
| `SQSMessageBus` | `IMessageBus` | Foundatio.AWS |
| `SQSQueue<T>` | `IQueue<T>` | Foundatio.AWS |
| `SqsMessageTransport` | `IMessageTransport` ([Messaging](/guide/messaging)) | Foundatio.AWS |

## Installation

```bash
dotnet add package Foundatio.AWS
```

## S3FileStorage

Store files in Amazon S3 with full support for buckets, prefixes, and metadata.

```csharp
using Foundatio.Storage;

var storage = new S3FileStorage(o =>
{
    o.ConnectionString = connectionString;
    // Or: o.Bucket = "my-files"; o.Region = RegionEndpoint.USEast1;
});

await storage.SaveFileAsync("documents/report.pdf", pdfStream);
```

### Configuration

| Option | Type | Required | Description |
|--------|------|----------|-------------|
| `Bucket` | `string` | ✅ | S3 bucket name |
| `Region` | `RegionEndpoint` | ✅ | AWS region |
| `ConnectionString` | `string` | | Parses all settings |
| `Credentials` | `AWSCredentials` | | AWS credentials |
| `ServiceUrl` | `string` | | Custom endpoint (e.g. Floci) |

For additional options, see [S3FileStorageOptions source](https://github.com/FoundatioFx/Foundatio/blob/main/src/Foundatio.AWS/Storage/S3FileStorageOptions.cs).

## SQSMessageBus

AWS SNS/SQS message bus for pub/sub messaging using the SNS fan-out pattern.

```csharp
using Foundatio.Messaging;

var messageBus = new SQSMessageBus(o =>
{
    o.ConnectionString = connectionString;
    o.Topic = "events";
    // Optional: Specify queue name for durable subscriptions
    // o.SubscriptionQueueName = "my-service-queue";
});

await messageBus.SubscribeAsync<OrderCreated>(async order =>
{
    Console.WriteLine($"Order created: {order.OrderId}");
});

await messageBus.PublishAsync(new OrderCreated { OrderId = 123 });
```

### Configuration

| Option | Type | Required | Default | Description |
|--------|------|----------|---------|-------------|
| `Topic` | `string` | ✅ | | SNS topic name for publishing |
| `ConnectionString` | `string` | | | Connection string |
| `Credentials` | `AWSCredentials` | | | AWS credentials |
| `Region` | `RegionEndpoint` | | | AWS region |
| `ServiceUrl` | `string` | | | Custom endpoint (e.g. Floci) |
| `CanCreateTopic` | `bool` | | `true` | Auto-create SNS topic if missing |
| `SubscriptionQueueName` | `string` | | Random | SQS queue name (use for durable subscriptions) |
| `SubscriptionQueueAutoDelete` | `bool` | | `true` | Auto-delete queue on dispose (set `false` for durable) |
| `ReadQueueTimeout` | `TimeSpan` | | 20s | Long polling timeout |
| `DequeueInterval` | `TimeSpan` | | 1s | Interval between dequeue attempts |
| `MessageVisibilityTimeout` | `TimeSpan?` | | 30s (SQS) | Message visibility timeout |
| `SqsManagedSseEnabled` | `bool` | | `false` | Enable SQS managed encryption (SSE-SQS) |
| `KmsMasterKeyId` | `string` | | | KMS key ID for encryption (SSE-KMS) |
| `KmsDataKeyReusePeriodSeconds` | `int` | | 300 | KMS key reuse period |
| `TopicResolver` | `Func<Type, string>` | | | Route message types to different topics |

For additional options, see [SQSMessageBusOptions source](https://github.com/FoundatioFx/Foundatio/blob/main/src/Foundatio.AWS/Messaging/SQSMessageBusOptions.cs).

### Architecture

The `SQSMessageBus` uses the SNS fan-out pattern:

- **Publishing**: Messages are published to an SNS topic
- **Subscribing**: Each subscriber gets its own SQS queue subscribed to the SNS topic
- **Durable Subscriptions**: Use `SubscriptionQueueName` and set `SubscriptionQueueAutoDelete = false` to persist queues across restarts
- **Policy Management**: Queue policies are automatically configured to allow SNS to deliver messages

### Durable Subscriptions Example

```csharp
var messageBus = new SQSMessageBus(o =>
{
    o.ConnectionString = connectionString;
    o.Topic = "events";
    o.SubscriptionQueueName = "order-service-events";
    o.SubscriptionQueueAutoDelete = false; // Queue persists across restarts
});
```

## SQSQueue

AWS SQS queue implementation for reliable work item processing.

```csharp
using Foundatio.Queues;

var queue = new SQSQueue<WorkItem>(o => o
    .ConnectionString(connectionString)
    .Name("work-items"));

await queue.EnqueueAsync(new WorkItem { Data = "Hello" });
var entry = await queue.DequeueAsync();
```

### Configuration

| Option | Type | Required | Default | Description |
|--------|------|----------|---------|-------------|
| `Name` | `string` | ✅ | | Queue name (a `.fifo` suffix selects a FIFO queue) |
| `ConnectionString` | `string` | | | Connection string |
| `Region` | `RegionEndpoint` | | | AWS region |
| `Credentials` | `AWSCredentials` | | | AWS credentials |
| `ServiceUrl` | `string` | | | Custom endpoint (e.g. Floci) |
| `CanCreateQueue` | `bool` | | `true` | Auto-create queue |
| `SupportDeadLetter` | `bool` | | `true` | Create and use a `-deadletter` queue |
| `ReadQueueTimeout` | `TimeSpan` | | 20s | Long polling timeout |
| `DequeueInterval` | `TimeSpan` | | 1s | Interval between dequeue attempts when the queue is empty |
| `RetryDelay` | `Func<int, TimeSpan>` | | Exponential | Visibility delay before an abandoned message is retried |
| `SqsManagedSseEnabled` | `bool` | | `false` | Enable SQS managed encryption (SSE-SQS) |
| `KmsMasterKeyId` | `string` | | | KMS key ID for encryption (SSE-KMS) |
| `KmsDataKeyReusePeriodSeconds` | `int` | | | KMS data key reuse period, in seconds |

For additional options, see [SQSQueueOptions source](https://github.com/FoundatioFx/Foundatio/blob/main/src/Foundatio.AWS/Queues/SQSQueueOptions.cs).

### Fair Queues and Message Groups

SQS [fair queues](https://docs.aws.amazon.com/AWSSimpleQueueService/latest/SQSDeveloperGuide/sqs-fair-queues.html) stop one noisy tenant from delaying everyone else in a shared standard queue. They are enabled by sending a `MessageGroupId` (your tenant or customer id) with each message. Foundatio exposes this as `QueueEntryOptions.GroupId`:

```csharp
// Derive the tenant from the payload once...
var queue = new SQSQueue<ImportRequest>(o => o
    .ConnectionString(connectionString)
    .Name("imports")
    .GroupId(r => r.TenantId));

await queue.EnqueueAsync(importRequest);

// ...or set it per call
await queue.EnqueueAsync(importRequest, new QueueEntryOptions { GroupId = "tenant-123" });
```

Things to know:

- **A standard queue is enough.** No queue setting and no consumer change are needed, and messages in the same group can still be processed in parallel. `GroupId` on a standard queue does not provide ordering.
- **FIFO queues use the same field for ordering.** On a `.fifo` queue, messages in a group are delivered one at a time in order, and SQS requires a group id on every message. FIFO queues reject a positive per-message `DeliveryDelay`, and an abandoned message with a `RetryDelay` holds back the rest of its group until it is retried.
- **Group ids are limited to 128 characters** of alphanumerics and punctuation (no spaces).
- **FIFO deduplication follows the queue.** A `UniqueId` is sent as `MessageDeduplicationId`. Without one, SQS derives the id from the body when the queue has `ContentBasedDeduplication` enabled; otherwise a random id is generated. The setting is read once per queue, on the first send without a `UniqueId`, and is not polled. If it is turned off later, the send is retried once with a generated id. If it is turned on later, generated ids keep being sent, which is valid but bypasses content-based deduplication until the queue is reopened.
- **Set it on every message.** SQS treats a message without a group id as its own tenant.
- **Consumer concurrency matters.** SQS marks a tenant as noisy when it holds more than 10% of in-flight messages (with at least 30 in flight) or more than 10% of recent processing time. `SQSQueue` receives one message per worker loop, so run enough workers or instances for the in-flight share to be meaningful.
- **Monitor with CloudWatch.** Compare `ApproximateNumberOfMessagesVisible` with the `...InQuietGroups` metrics to confirm quiet tenants are not affected.

### Dead Letter Behavior

`SQSQueue` creates a `<name>-deadletter` queue with a native SQS redrive policy, and moves a message there itself once `Retries` is exceeded. FIFO queues use `<name>-deadletter.fifo`, because AWS requires the dead-letter queue of a FIFO queue to be a FIFO queue ([CreateQueue](https://docs.aws.amazon.com/AWSSimpleQueueService/latest/APIReference/API_CreateQueue.html)). Without a dead-letter queue, the message is deleted once `Retries` is exceeded. If the dead-letter queue can't be resolved, the error is logged and the message stays on the source queue to be retried. `GetDeadletterItemsAsync` is not supported for SQS; read the dead-letter queue directly. The dead-letter queue uses the same encryption settings as the source queue, and its name must fit the 80-character SQS limit, so a source queue name can be at most 69 characters (including `.fifo`). Moving a message is at-least-once: the copy is sent before the original is deleted, so a failed delete can leave the message in both queues. `RetryDelay` is applied as the visibility timeout and capped at the SQS maximum of 12 hours.

Deleting a queue takes up to 60 seconds in SQS, and a send during that window can succeed and then be lost with the queue ([DeleteQueue](https://docs.aws.amazon.com/AWSSimpleQueueService/latest/APIReference/API_DeleteQueue.html)). Stop producers and workers before `DeleteQueueAsync` and wait at least 60 seconds before reusing the name. After a `QueueDoesNotExistException`, the cached queue url is cleared so the next call recreates the queue.

## Messages and Events

`SqsMessageTransport` runs [Messaging](/guide/messaging) on SQS queues and SNS topics. Register it with `UseSqs`:

```csharp
builder.Services.AddFoundatioMessaging(m => m
    .UseSqs(new SqsMessageTransportOptions { ConnectionString = "Region=us-east-1", Prefix = "prod-" })
    .AddConsumer<SendReceiptHandler>());
```

- **Delays**: sends and publishes can be delayed by up to 13 days. SQS delays a send to a standard queue for its first 15 minutes. The rest of a longer delay, publish delays and FIFO delays are applied by hiding the message when it arrives early, and again every 11 hours, until it is due. Only sends delayed by more than 13 days are sent again, after 13 days.
- **In-flight quota**: hidden messages count toward SQS's quota of about 120,000 in flight per queue, past which SQS refuses every receive of the queue with `OverLimit`. On a standard queue with 50,000 in flight, an early message is sent again with a delay of up to 15 minutes instead, at a send, a receive and a delete every 15 minutes. Receivers read the count again after every 1,000 hides, so receivers hiding a burst of long delays together stop near 50,000 plus 1,000 each. A receiver refused with `OverLimit` sends early messages again for a minute and releases the last 1,000 it hid. FIFO queues can only hide. Use jobs for long or high-volume delays.
- **Receives**: a receive long-polls for up to 20 seconds and returns at most 10 messages, so a receiver takes up to 16 receives at once (`MaxConcurrentReceives`) to keep handlers busy, and Foundatio receives ahead of free handler slots (`ReceiveAhead`): messages wait, leased and renewed, until a handler is free. While the queue is drained, only one receive long-polls; each that returns a full batch lets one more poll. The 16 receives and reading ahead were measured on the Floci emulator, not yet on real AWS, which may return short batches from a backlog and so park receives sooner. SQS hands each message, and each FIFO group with a message in flight, to one receive at a time. The early messages a receive gets are hidden with one `ChangeMessageVisibilityBatch` call, or sent again with one `SendMessageBatch` and one `DeleteMessageBatch`.
- **Size**: sends to a queue may be 1,020 KiB and publishes 252 KiB (SQS takes 1 MiB, SNS 256 KiB, less the transport's 4 KiB envelope); queues created with a smaller `MaximumMessageSize` are raised to 1 MiB on first use.
- **Settlement**: completions, renewals and abandons are sent as batch calls of up to 10 messages, as a group commit: at once while no call is in flight, otherwise with the next call. On a standard queue, a call that is not full waits until 20 ms after the previous one started, so a steady stream of completions shares calls; FIFO queues don't wait.
- **Fair queues**: on standard queues a send's `GroupKey` becomes its `MessageGroupId`, so SQS [fair queues](#fair-queues-and-message-groups) keep one tenant's burst from delaying the others; it orders nothing (`FairGroups`, not `OrderedGroups`), and a publish's key is dropped by SNS. Set it for every message from [outgoing middleware](/guide/messaging#outgoing-middleware) with `context.GroupKey ??= tenantId`.
- **Names**: a queue or topic name with a `.`, or too long with its prefix, and every subscription and dead-letter queue, gets a hash suffix; `IMessageAdmin.GetAddressAsync(source)` returns the SQS and SNS names, URLs and ARNs (for KEDA, alarms and IAM), each receiver logs them at Information, and `StrictNames = true` throws instead of hashing. The [README](https://github.com/FoundatioFx/Foundatio/tree/main/src/Foundatio.AWS#physical-names) has the full mapping.
- **Crash backstop**: each queue and durable subscription queue gets a redrive policy to its `-dlq` queue at `MaxReceiveCount` receives (default 100), on existing queues too, so a message that crashes the process every time it is handled ends in the dead letters instead of a crash loop.
- **Sends**: single sends and publishes made at the same time to one queue or topic share batch calls, as a group commit, without waiting for others to gather.

See [Using SQS](/guide/messaging#using-sqs) and the [package README](https://github.com/FoundatioFx/Foundatio/tree/main/src/Foundatio.AWS#message-transport-preview) for options, delays, quotas and IAM actions.

There is no SQS job store: alongside this transport, store [Durable Jobs](/guide/durable-jobs) in [Redis](/guide/durable-jobs#using-redis) or [SQL Server](/guide/durable-jobs#using-sql-server), the job stores instances share.

### Monitoring Messages

The transport's `GetStatsAsync` reads SQS's approximate counts for the source's queue and its `-dlq` queue, two `GetQueueAttributes` calls. They can take a minute to catch up after sends and settlements.

- **Queued**: visible messages. That includes delayed messages SQS could not delay itself, until a receiver first hides them.
- **Delayed**: the delays SQS applies, on standard queues for up to 15 minutes (the first 15 minutes of a longer delay). Null on FIFO queues (`Fifo`, or those `FifoWhere` picks).
- **InFlight**: every hidden message, so retries waiting out their delay and early messages hidden until due count here too. To scale workers, add what they are handling from the `foundatio.messaging.source.processing` gauge to `Queued`; see [What each process is handling](/guide/monitoring#what-each-process-is-handling).
- **DeadLettered**: every message in the `-dlq` queue.

Instance subscriptions are not counted (null), and a queue that does not exist counts as empty.

## Running the Tests

The AWS provider lives in the [Foundatio repository](https://github.com/FoundatioFx/Foundatio) under `src/Foundatio.AWS`, with its tests in `tests/Foundatio.AWS.Tests`. The tests run against [Floci](https://github.com/floci-io/floci), a local AWS emulator, at `http://localhost:4566`. Start it from the repository root and run them:

```bash
docker compose up -d floci
dotnet test --project tests/Foundatio.AWS.Tests/Foundatio.AWS.Tests.csproj
```

The SQS message bus tests read their connection string from `ConnectionStrings:SQSMessageBus` (environment variable `ConnectionStrings__SQSMessageBus`); the SQS queue and S3 tests always use `localhost:4566`.

## Next Steps

- [File Storage Guide](/guide/storage) - Usage patterns
- [Queues Guide](/guide/queues) - Queue processing patterns
- [Messaging Guide](/guide/messaging) - Commands and events on this transport
- [Message Bus Guide](/guide/message-bus) - `IMessageBus` pub/sub (legacy)
- [Serialization](/guide/serialization) - Configure serialization
