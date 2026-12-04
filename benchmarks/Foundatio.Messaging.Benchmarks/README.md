# Foundatio.Messaging.Benchmarks

Measures v2 messaging (`IMessageClient` and handlers), the legacy Foundatio API (`IQueue<T>`, `IMessageBus`) and the raw
client SDK doing the same work, on the same broker. Each run is one process and prints one JSON line (throughput, client
CPU and allocations per message, GC counts, latency percentiles, broker calls); `--out file.jsonl` appends it.

```bash
dotnet build benchmarks/Foundatio.Messaging.Benchmarks -c Release
B=benchmarks/Foundatio.Messaging.Benchmarks/bin/Release/net10.0/Foundatio.Messaging.Benchmarks

# drain a prefilled backlog of 20,000 100-byte messages with 16 handlers
taskset -c 6-9 $B --transport redis --api v2 --scenario consume --concurrency 16 --payload 100 --count 20000
```

| Option | Values |
| --- | --- |
| `--transport` | `inmemory` (v2 and jobs only: core's own cost), `redis`, `rabbitmq`, `kafka` (`--kip848` for the consumer group protocol), `sqs` (`--fifo`), `servicebus`, `azurestorage` (no legacy topic), `sqlserver` (v2 and jobs) |
| `--api` | `v2`, `legacy`, `raw`, or `jobs`: durable jobs on the transport's job store (`inmemory`, `redis`, `sqlserver`), a send enqueuing a job and handling running a job worker with the concurrency as its slots; patterns, groups and delays don't apply |
| `--pattern` | `queue` (send to a queue) or `topic` (publish to a durable subscription) |
| `--scenario` | `publish` (single sends from `--publishers` tasks), `publishbatch` (`--batch` per call), `consume` (drain a prefilled backlog of `--count`), `latency` (send at `--rate` per second for `--duration` seconds; p50/p95/p99 from send to handler), `idle` (receivers running on an empty source for `--duration` seconds), `startup` (start a receiver, wait `--idle-ms`, then time the first message) |
| `--concurrency` | handler concurrency (1, 16, 64) |
| `--payload` | body size in bytes |
| `--groups`, `--delay-ms`, `--work-ms` | ordered groups, delayed delivery, handler time |
| `--alloc-types` | print the types allocated during the measurement |
| `--kafka-linger-ms` | the Kafka producers' `linger.ms` (v2 and raw); without it, the transport's default |

Broker calls are counted from the client: Redis commands through the StackExchange.Redis profiler, SQS requests by
`X-Amz-Target`, Storage queue requests by method and target (`GET messages` receives, `DELETE message` completes), Service Bus operations from the SDK's EventSource, and RabbitMQ message counts from the management API
(`RABBITMQ_MANAGEMENT=http://guest:guest@host:port`). Kafka calls are not counted. Connection strings come from
`REDIS_CONNECTION`, `RABBITMQ_CONNECTION`, `KAFKA_BOOTSTRAP_SERVERS`, `SQS_CONNECTION`, `SERVICEBUS_CONNECTION`, `AZURE_STORAGE_CONNECTION` (default `UseDevelopmentStorage=true`) and `SQLSERVER_CONNECTION` (the database must exist; v2 uses the `bench` schema, and each jobs run a schema of its own that it drops at the end).

The raw targets are careful hand-written consumers (batched receives, group-committed acknowledgements where the broker
has them) without leases, retries, dead letters or delays, so they are a floor, not a like-for-like replacement. Pin
the process with `taskset`, run one broker at a time, and interleave the configurations you compare.

Size runs so that start-up and JIT warm-up don't dominate: a `consume` result's throughput is measured from the first
handled message, and `StartMs` (receiver start) and `FirstMessageMs` are reported separately, but a short run is still
mostly warm-up. Use at least 1,000,000 messages on Kafka and 300,000 on Redis; at 60,000, Kafka v2 looks less than half
as fast as it is. The raw Kafka target reads its four partitions with one consumer each.
