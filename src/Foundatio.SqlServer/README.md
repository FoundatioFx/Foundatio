![Foundatio](https://raw.githubusercontent.com/FoundatioFx/Foundatio/master/media/foundatio-dark-bg.svg#gh-dark-mode-only "Foundatio")![Foundatio](https://raw.githubusercontent.com/FoundatioFx/Foundatio/master/media/foundatio.svg#gh-light-mode-only "Foundatio")

[![Build status](https://github.com/FoundatioFx/Foundatio/workflows/Build/badge.svg)](https://github.com/FoundatioFx/Foundatio/actions)
[![NuGet Version](http://img.shields.io/nuget/v/Foundatio.SqlServer.svg?style=flat)](https://www.nuget.org/packages/Foundatio.SqlServer/)
[![feedz.io](https://img.shields.io/badge/endpoint.svg?url=https%3A%2F%2Ff.feedz.io%2Ffoundatio%2Ffoundatio%2Fshield%2FFoundatio.SqlServer%2Flatest)](https://f.feedz.io/foundatio/foundatio/packages/Foundatio.SqlServer/latest/download)
[![Discord](https://img.shields.io/discord/715744504891703319)](https://discord.gg/6HxgFCx)

Pluggable foundation blocks for building loosely coupled distributed apps.

`Foundatio.SqlServer` keeps Foundatio's durable jobs, messages and distributed locks in SQL Server (2016 or later, or Azure SQL), on plain ADO.NET (`Microsoft.Data.SqlClient`). An app whose durable state already lives in SQL Server needs no Redis or broker for them, and can enqueue jobs and send messages in its own transaction.

```bash
dotnet add package Foundatio.SqlServer
```

## Durable jobs

```csharp
builder.Services.AddFoundatioJobs(j => j
    .UseSqlServer(builder.Configuration.GetConnectionString("App")!)
    .AddJob<GenerateReportJob>());
```

- Jobs are rows of the `jobs` table, plus `job_keys` for the concurrency keys running jobs hold, in the `foundatio` schema (`SqlServerJobStoreOptions.Schema`).
- Every time comes from the database's clock (`SYSUTCDATETIME()`), so workers with skewed clocks agree. Claims read due jobs with `UPDLOCK, READPAST`, so workers never wait for each other's claims, with or without `READ_COMMITTED_SNAPSHOT`. Claims that meet jobs with concurrency keys take turns per job name, under an application lock, so they never deadlock.
- Nothing waits for an app's open transaction: a job it enqueued is invisible until it commits. Without `READ_COMMITTED_SNAPSHOT`, `GetAsync`, queries and counts wait at most half a second for a row another transaction holds, then skip such rows.
- The table is clustered on an increasing sequence; counts by state and name, as the backlog metrics and the monitor take them, seek one narrow index, so they read about one 8 KB page per 200 jobs counted (466 pages for 100,000 jobs, against 15,000 for the table); they are exact, so their cost still grows with the backlog.
- A due job whose concurrency key another job holds is set aside (its due time cleared) and made due again by the job that releases the key, so a hot key never makes claims scan. A deduplication key is a filtered unique index.
- Completions that finish together share one transaction and commit. A run that succeeds with no retention is deleted at once; other expired jobs are swept in the background, a few thousand a second at most.
- A job enqueued in the same process wakes its worker at once. While a worker's claims find nothing, one query per worker process (`WatchForNewJobs`, on by default) reads the end of the `jobs` table every few milliseconds, skipping locked rows, so the worker starts a job another process enqueues about 15 ms later instead of at its next poll (`JobsOptions.PollInterval`, a second). It runs up to 30 seconds at a time on a connection of its own, outside the pool; polls still find delayed jobs coming due, expired leases and other processes' retries.
- Ids are at most 450 characters, job names 200 and keys 400, compared case-sensitively whatever the database's collation.

## Message transport (preview)

```csharp
builder.Services.AddFoundatioMessaging(m => m
    .UseSqlServer(builder.Configuration.GetConnectionString("App")!)
    .UseServiceName("billing")
    .AddConsumer<SendReceiptHandler>());
```

- Every queue, durable subscription, instance subscription and dead-letter queue is a set of rows of the `messages` table, keyed by source. A publish copies the message to each of the topic's subscriptions (`message_subscriptions`) in one statement.
- A receive leases the messages due longest with `UPDLOCK, READPAST` and a new lease token; a stale settlement, whose token no longer matches, throws `MessageLeaseLostException` and leaves the newer delivery alone. Completions are batched.
- Delays and retry delays are unlimited and timed by the database. `DeduplicationId` is remembered per destination for `DeduplicationWindow` (5 minutes) in `message_deduplication`, in the send's transaction. Groups are not ordered.
- Receivers poll, backing off from `MinPollInterval` (20 ms) to `MaxPollInterval` (1 s) while a source is empty; sends through the same transport wake its receivers at once. While a receiver waits, one query per transport (`WatchForNewMessages`, on by default) reads the end of the `messages` table every few milliseconds, skipping locked rows, and wakes receivers of the sources other processes send to, about 10 ms after the send. It runs up to 30 seconds at a time on a connection of its own, outside the pool. Instance subscriptions heartbeat every third of `InstanceSubscriptionTimeout` (30 s), and lapsed ones are removed with their messages.
- The polls, heartbeats and sweeps of the transport and the job store start with `/* foundatio:background */`, so a tracing filter can drop their spans: `AddSqlClientInstrumentation(o => o.Filter = c => !FoundatioDiagnostics.IsBackgroundCommand(c))`.
- `GetStatsAsync` counts queued (including deliveries whose lease ran out), delayed, in-flight and dead-lettered messages, and `OldestQueuedAt` is when the longest-waiting queued message became ready. Rows locked by other transactions are skipped, so a count never waits.
- Messages are at most `MaxMessageSize` (16 MiB, up to 1 GiB) with their headers; names are at most 200 characters.

## Transactional enqueue and send

Begin your transaction with `SqlServerTransactionScope.Begin`, and the jobs you enqueue and the messages you send or publish while it is open are written in it: stored with your data when it commits, never seen if it rolls back.

```csharp
await using var connection = new SqlConnection(connectionString);
await connection.OpenAsync();
await using var transaction = SqlServerTransactionScope.Begin(connection);

await UpdateOrderAsync(connection, transaction.Transaction, orderId);
await messages.PublishAsync(new OrderPlaced(orderId));
await jobs.EnqueueAsync(new GenerateInvoice(orderId));

await transaction.CommitAsync();                     // disposing without committing rolls back
```

- To join a transaction you began yourself, such as EF Core's, open `new SqlServerTransactionScope((SqlTransaction)db.Database.CurrentTransaction!.GetDbTransaction())` around the writes and commit it yourself. Workers in other processes then see the writes through their watch or at their next poll, this process's at their next poll, and the test harness's in-memory transport and job store throw, since they can't tell when it commits.
- A send, publish or enqueue that can't be written in the transaction, such as a publish through `ForTopics` to another transport or an enqueue on a Redis job store, throws `InvalidOperationException` instead of happening outside it. The EF Core outbox (Foundatio.EntityFrameworkCore) stages for every transport and job store.
- The connection must be open and to the database the store or transport uses; a write through a connection to another database throws `InvalidOperationException`. Only enqueues, sends and publishes join the transaction.
- After `CommitAsync`, this process's workers and receivers are woken; others see the writes within milliseconds through their watch, or at their next poll. A duplicate (an existing job id or deduplication key, or a `DeduplicationId` already seen) leaves the transaction usable; any other error in a write rolls the whole transaction back. The writes take no key-range locks, so an open transaction never blocks other enqueues and sends.
- In a scope from `Begin`, the `foundatio.jobs.enqueued` count and the local worker's wake-up happen after `CommitAsync`, so a rolled-back enqueue is never counted. In a scope over your own transaction, they happen when the enqueue returns, before your commit.
- The components' own connections never join an ambient `System.Transactions.TransactionScope` (they set `Enlist=false`). To make writes part of one, open your connection inside it and pass it: `new SqlServerTransactionScope(connection)`.

## Locks

```csharp
ILockProvider locker = new SqlServerLockProvider(connectionString);
await using var handle = await locker.AcquireAsync("resource-key");
```

Each held lock is a row of the `locks` table, expiring on the database's clock. A waiting acquire polls, backing off from 50 ms to a second and never past the holder's expiry; a release through the same provider wakes its waiters in the process at once.

## Schema

Each component creates its schema and tables on first use, under an application lock so processes starting together don't race; that needs permission to create them. To create them in your migrations instead, set `CreateSchema = false` and run the idempotent script each component returns (one batch, no `GO`):

```csharp
migrationBuilder.Sql(SqlServerJobStore.GetSchemaScript());
migrationBuilder.Sql(SqlServerMessageTransport.GetSchemaScript());
migrationBuilder.Sql(SqlServerLockProvider.GetSchemaScript());
```

The scripts need SQL Server 2016 or later (compatibility level 130, for `OPENJSON`). They set the options filtered indexes need, so they also run through `sqlcmd`, and running one again adds any index it is missing. Identifier columns use the `Latin1_General_100_BIN2` collation, so ids and names compare case-sensitively in any database. A schema creation that fails (no permission, database down) is logged and tried again on a later call, at most once a second, backing off to every 30 seconds; calls meanwhile fail with its error.

## Performance

Every job and message operation is a short transaction, so throughput follows the database's commit latency: more concurrent handlers or workers share commits (group commit) and go faster. On a 4-core SQL Server 2022 container, 16 handlers consumed about 18,000 messages a second and 16 job worker slots ran about 1,200 jobs a second (about 5,000 with 64 slots). Keep retention short for high-volume jobs, as each retained job is a row.

## Tests

The tests read `ConnectionStrings:SqlServerConnectionString` (default `Server=127.0.0.1,1433;Database=foundatio_tests;User Id=sa;Password=Foundatio!Test123;TrustServerCertificate=true`, the `sqlserver` service of the repo's `docker-compose.yml`) and create the database when it is missing.

```bash
docker compose up -d sqlserver
dotnet test --project tests/Foundatio.SqlServer.Tests/Foundatio.SqlServer.Tests.csproj
```
