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
- Every time comes from the database's clock (`SYSUTCDATETIME()`), so workers with skewed clocks agree. Claims read due jobs with `UPDLOCK, READPAST`, so workers never wait for each other's claims, with or without `READ_COMMITTED_SNAPSHOT`.
- A due job whose concurrency key another job holds is set aside (its due time cleared) and made due again by the job that releases the key, so a hot key never makes claims scan. A deduplication key is a filtered unique index.
- Completions that finish together share one transaction and commit. A run that succeeds with no retention is deleted at once; other expired jobs are swept in the background, a few thousand a second at most.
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
- Receivers poll, backing off from `MinPollInterval` (20 ms) to `MaxPollInterval` (1 s) while a source is empty; sends through the same transport wake its receivers at once. Instance subscriptions heartbeat every third of `InstanceSubscriptionTimeout` (30 s), and lapsed ones are removed with their messages.
- `GetStatsAsync` counts queued (including deliveries whose lease ran out), delayed, in-flight and dead-lettered messages, and `OldestQueuedAt` is when the longest-waiting queued message became ready. Rows locked by other transactions are skipped, so a count never waits.
- Messages are at most `MaxMessageSize` (16 MiB, up to 1 GiB) with their headers; names are at most 200 characters.

## Transactional enqueue and send

Open a `SqlServerTransactionScope` on your transaction, and the jobs you enqueue and the messages you send or publish while it is open are written in it: stored with your data when it commits, never seen if it rolls back.

```csharp
await using var connection = new SqlConnection(connectionString);
await connection.OpenAsync();
await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();

await UpdateOrderAsync(connection, transaction, orderId);
using (new SqlServerTransactionScope(transaction))
{
    await messages.PublishAsync(new OrderPlaced(orderId));
    await jobs.EnqueueAsync(new GenerateInvoice(orderId));
}

await transaction.CommitAsync();
```

- With EF Core, pass `(SqlTransaction)db.Database.CurrentTransaction!.GetDbTransaction()` after `db.Database.BeginTransactionAsync()`.
- The connection must be open and to the database the store or transport uses; a write through a connection to another database throws `InvalidOperationException`. Only enqueues, sends and publishes join the transaction.
- Workers and receivers see the writes once the transaction commits, at their next poll. An error in a write rolls the whole transaction back.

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

The scripts need SQL Server 2016 or later (compatibility level 130, for `OPENJSON`). Identifier columns use the `Latin1_General_100_BIN2` collation, so ids and names compare case-sensitively in any database.

## Performance

Every job and message operation is a short transaction, so throughput follows the database's commit latency: more concurrent handlers or workers share commits (group commit) and go faster. On a 4-core SQL Server 2022 container, 16 handlers consumed about 18,000 messages a second and 16 job worker slots ran about 1,200 jobs a second (about 5,000 with 64 slots). Keep retention short for high-volume jobs, as each retained job is a row.

## Tests

The tests read `ConnectionStrings:SqlServerConnectionString` (default `Server=127.0.0.1,1433;Database=foundatio_tests;User Id=sa;Password=Foundatio!Test123;TrustServerCertificate=true`, the `sqlserver` service of the repo's `docker-compose.yml`) and create the database when it is missing.

```bash
docker compose up -d sqlserver
dotnet test --project tests/Foundatio.SqlServer.Tests/Foundatio.SqlServer.Tests.csproj
```
