# Durable Jobs

Background work you can track: arguments, progress, cancellation, retries, delays and CRON schedules. Jobs are stored, so they survive restarts and run on whichever instance is free.

Use a job when you need status, progress, cancellation or a schedule. Otherwise a [message](./messaging) is simpler.

## Quick start

```csharp
using Foundatio.Jobs;                   // IJobClient, IJobHandler, [Job], EnqueueOptions, JobsStatus
using Foundatio.Jobs.Store;             // store options, such as RedisJobStoreOptions and SqlServerJobStoreOptions
using Foundatio.Resilience;             // RetryPolicy

// Arguments are the job's contract. Producers only need this record.
[Job(Name = "reports.generate")]
public record GenerateReport(string Format, int Days);

public class GenerateReportJob(IReportService reports) : IJobHandler<GenerateReport>
{
    public async Task HandleAsync(GenerateReport args, IJobContext context, CancellationToken ct)
    {
        for (int day = 1; day <= args.Days; day++)
        {
            await reports.ProcessDayAsync(day, ct);
            await context.ReportProgressAsync(day * 100 / args.Days, $"Day {day} of {args.Days}", ct);
        }
    }
}

// A job without arguments, enqueued by its type or run on a CRON schedule.
[Job(Name = "reports.cleanup")]
public class CleanupJob(IReportService reports) : IJobHandler
{
    public Task HandleAsync(IJobContext context, CancellationToken ct) =>
        reports.DeleteOlderThanAsync(context.ScheduledFor.AddDays(-30), ct);
}

builder.Services.AddFoundatioJobs(j => j
    .UseInMemory()                            // or UseRedis() or UseSqlServer(); see Using Redis
    .AddJob<GenerateReportJob>()
    .AddCronJob<CleanupJob>("0 3 * * *"));    // 03:00 UTC daily

app.MapPost("/reports", async (IJobClient jobs) =>
{
    var job = await jobs.EnqueueAsync(new GenerateReport("pdf", 30));
    return Results.Accepted($"/reports/{job.Id}", new { job.Id });
});

app.MapGet("/reports/{id}", async (string id, IJobClient jobs) =>
    await jobs.GetAsync(id) is { } job
        ? Results.Ok(new { job.State, job.Progress, job.Message })   // State serializes as its name, such as "Running"
        : Results.NotFound());
```

The worker and scheduler start with the host in any process that registers jobs. A process that only enqueues needs the argument records and the same store as the workers, such as `UseRedis()`. An in-memory store is private to its process, so jobs enqueued into it run only there.

A job with arguments is named after its arguments record, which is why `[Job(Name = ...)]` goes on `GenerateReport` rather than on the job class; putting it on the job class is rejected at startup. `[Job]` properties for hosted jobs (`Interval`, `InitialDelay`, `IsContinuous`, `IterationLimit`, `InstanceCount`) are rejected too: schedule an interval job with `AddCronJob` instead. A job without arguments is named after its class, so its attribute goes on the class.

### Naming jobs

Without the attribute, a job is named after the type's full name, so moving a class to another namespace renames its job: its history, deduplication keys and schedule. To name every job by one rule instead, set conventions before registering jobs, the same in every process that shares them:

```csharp
j.UseJobConventions(c => c.Name = type => $"{ModuleOf(type)}.{Kebab(type.Name)}")   // reports.generate-report
 .AddJob<GenerateReportJob>()
 .AddLegacyJob<CleanupJob>();
```

The convention is given the type a job is named after: the arguments record of a job with arguments, the class of one without, and `T` for a `LegacyJob<T>`. `[Job(Name = ...)]` wins over it, and returning null leaves the type to the default. Its names apply wherever the app names a job: enqueues, CRON schedules (whose default name is the job's), `RunJobsWhere`, the test harness, the backlog gauge's `AddJob<T>()` and `AddFoundatioCronJob<TJob>()` (called after `AddFoundatioJobs`). The static `JobNames.Of<T>()` knows no app's conventions and still gives the default name. Calling `UseJobConventions` after a job or schedule is registered throws, since they are already named.

## Using Redis

`UseInMemory()` keeps jobs in the process, so they are lost when it stops and other instances never see them; enqueuing a job the process doesn't run throws, since nothing else could run it. To share jobs between instances and keep them across restarts, store them in Redis with `dotnet add package Foundatio.Redis`, or in SQL Server (see [Using SQL Server](#using-sql-server)). Messaging and jobs don't need the same backend, so an app whose messaging runs on SQS, Kafka, Azure Service Bus, Azure Storage Queues or RabbitMQ can keep its jobs in either:

```csharp
builder.Services.AddSingleton<IConnectionMultiplexer>(await ConnectionMultiplexer.ConnectAsync("localhost"));
builder.Services.AddFoundatioJobs(j => j
    .UseRedis(new RedisJobStoreOptions { Prefix = "myapp:jobs" })   // or UseRedis() for the defaults
    .AddJob<GenerateReportJob>());
```

- `UseRedis()` uses the `IConnectionMultiplexer` registered in DI, and the host fails to start without one. To use another connection, call `UseRedis(connection, options)`; to build the options from configuration, pass a `Func<IServiceProvider, RedisJobStoreOptions>`. The connection stays yours. `UseRedis(builder.Configuration.GetConnectionString("Redis")!)` connects and registers the connection for you instead, shared with a messaging `UseRedis` given the same string.
- `RedisJobStoreOptions` is in `Foundatio.Jobs.Store`. Every process that enqueues or runs the same jobs must use the same `Prefix` and `Database`.
- The prefix is the store's hash tag, so on a cluster the whole store lives on one shard. Give each application its own prefix.
- Workers hear of jobs enqueued, retried or released by other processes over Redis pub/sub (sharded on a cluster), so an idle worker starts one within a few milliseconds. Polling every `JobsOptions.PollInterval` (a second) is the fallback for a lost wake-up and finds delayed jobs as they come due.

### Sharing Redis with a cache

Job keys have no TTL, and a job Redis evicts or loses on a restart is gone: its worker never runs it, and `WaitForCompletionAsync` never sees it finish. A cache Redis is usually set up the other way, to evict when full and often without persistence. To run both:

- **Best: a separate Redis for jobs** (and messaging), with `maxmemory-policy noeviction`, AOF or RDB persistence, and a replica. Pass it as `UseRedis(jobsConnection, options)` and keep the cache on its own connection.
- **One Redis for both** works only under a `volatile-*` policy (`volatile-lru`, `volatile-lfu`, `volatile-ttl`), with a TTL on every cache entry: Redis then evicts only cache entries. When nothing with a TTL is left and Redis is full, writes fail, and enqueuing throws `JobStoreException` instead of losing jobs. The Redis needs persistence for the jobs either way.
- **A separate database number doesn't separate them**: `maxmemory` and the eviction policy apply to the whole server, and Redis Cluster has only database 0. `RedisJobStoreOptions.Database` only keeps the keys apart, for example from a `FLUSHDB` of the cache's database.
- Under an `allkeys-*` policy, Redis can evict any job key. The store logs a warning the first time it is used when a primary has a `maxmemory` limit and such a policy; it doesn't stop it working.
- All of a store's jobs live on one cluster shard, so give that shard the memory for them (see [Retention and memory](#retention-and-memory)).

## Using SQL Server

`dotnet add package Foundatio.SqlServer` stores jobs in SQL Server 2016 or later, or Azure SQL, so they live with the rest of your data instead of in a Redis that may be a cache:

```csharp
builder.Services.AddFoundatioJobs(j => j
    .UseSqlServer(builder.Configuration.GetConnectionString("App")!)
    .AddJob<GenerateReportJob>());

// Or build the options, connection string included, when the store is created, and keep the tables in a schema of your choice
j.UseSqlServer(sp => new SqlServerJobStoreOptions
{
    ConnectionString = sp.GetRequiredService<IConfiguration>().GetConnectionString("App"),
    Schema = "jobs"
});
```

- Jobs are rows of a `jobs` table (plus `job_keys` for held concurrency keys) in the `foundatio` schema. The store creates them on first use, which needs permission to create tables. To create them in your migrations instead, set `CreateSchema = false` and run `SqlServerJobStore.GetSchemaScript(options)`, for example `migrationBuilder.Sql(SqlServerJobStore.GetSchemaScript())` in an EF Core migration. Every process that enqueues or runs the same jobs must use the same database and `Schema`.
- Times come from the database's clock (`SYSUTCDATETIME()`). Claims read due jobs with `UPDLOCK, READPAST`, so workers never wait for each other, and work the same with `READ_COMMITTED_SNAPSHOT` on, as Azure SQL has it.
- Ids are at most 450 characters, job names 200 and keys 400, and they compare case-sensitively whatever the database's collation.
- A job enqueued in the same process wakes its worker at once. For jobs other processes enqueue, each worker process runs one query, while its claims find nothing, that reads the end of the `jobs` table every few milliseconds and skips rows other transactions hold (`WatchForNewJobs`, on by default), so an idle worker starts such a job about 15 ms after the enqueue. Workers also poll the table (`JobsOptions.PollInterval`, a second), which finds delayed jobs coming due, expired leases, other processes' retries and anything the watch misses.
- Expired jobs are deleted in the background, a few thousand a second at most. Each retained job is a row; keep retention short for high-volume jobs, as with Redis.
- Throughput suits jobs counted in hundreds a second, not thousands. With jobs that do nothing, on a development SQL Server, one worker process at the default `MaxConcurrency` of 16 ran about 300 jobs a second and two about 480, where Redis ran 10,000 to 12,000; a job enqueued while the workers were idle started after about 45 ms (median), against about 1 ms on Redis, and one enqueued by another process waits for the next poll. Choose Redis for high-volume jobs, and SQL Server to keep jobs with your data and enqueue them in your transactions.

To enqueue a job in your own transaction, so it exists only if your changes commit, open a `SqlServerTransactionScope` (or, with EF Core on any job store, the [outbox](./outbox)'s scope):

```csharp
await using var transaction = SqlServerTransactionScope.Begin(connection);
// ... update your tables on the connection, in transaction.Transaction ...
await jobs.EnqueueAsync(new GenerateReport("pdf", 30));
await transaction.CommitAsync();
```

Workers in this process are woken when it commits, others see the job within milliseconds of the commit (or at their next poll), and nothing waits for the open transaction meanwhile. An enqueue that finds the job id or deduplication key already taken leaves the transaction usable; any other error in the enqueue rolls the whole transaction back. Only the enqueue joins it; the connection must be to the store's database. The enqueue is counted in `foundatio.jobs.enqueued` once `CommitAsync` commits, so a rolled-back one isn't; in a scope over a transaction you began yourself, it is counted when it returns. See [Sending in a transaction](./messaging#sending-in-a-transaction) for the rules both kinds of scope follow.

## Running a job

- **Return** to succeed. **Throw** to fail; the job is retried by its `RetryPolicy` (5 attempts with backoff by default).
- `IJobContext` gives the job its `JobId`, `Attempt`, `CorrelationId`, `Headers` and `ScheduledFor` (when it was first due, the same on every attempt), and `ReportProgressAsync` to [report progress](#reporting-progress) and a result message.
- The cancellation token fires when someone calls `CancelAsync`: at once when the job runs in the process that cancels it, otherwise once the worker running it next renews its lease (within about 5 seconds). The job ends as `Cancelled`. If it finishes anyway, the result counts.
- Stopping the host doesn't cancel running jobs at once. As soon as the host begins stopping, the worker stops claiming and the scheduler stops creating occurrences (message handlers stop receiving at the same moment). The worker then waits up to `JobsOptions.ShutdownTimeout` (20 seconds, set with `j.Configure(o => o.ShutdownTimeout = ...)`) for running jobs to finish, then fires their cancellation token and gives them 5 more seconds. A job interrupted by shutdown is run again later and the interrupted attempt is not counted. Jobs and messages drain at the same time, so keep each `ShutdownTimeout` plus 5 seconds under the host's `HostOptions.ShutdownTimeout` (30 seconds by default) and your orchestrator's grace period.
- The token also fires when the worker can no longer renew the job's lease, shortly before another worker could take it. If the job finishes anyway before another worker claims it, its result is recorded; otherwise it isn't, and the job runs again. A job that stops because of this token runs again at once, using an attempt.
- Jobs run at least once. Make them safe to repeat.
- A job is identified by the runtime type of its arguments, so arguments passed as `object` or a base type run the job for their actual type.

```csharp
j.AddJob<GenerateReportJob>(new JobTypeOptions
{
    MaxConcurrency = 2,                                         // per instance
    RetryPolicy = new RetryPolicy { MaxAttempts = 3 }.DoNotRetry<InvalidReportException>()
});

// or from configuration bound after your registrations; the factory runs when the host starts
j.AddJob<GenerateReportJob>(sp => new JobTypeOptions { MaxConcurrency = sp.GetRequiredService<IOptions<ReportSettings>>().Value.Workers });
```

Set a job's options once. Registering a job again is fine, and options given later replace the defaults of a registration without them, such as the one `AddCronJob<TJob>` adds; two different sets of options for one job throw. `JobsOptions`, which `j.Configure(...)` changes, is a standard options class, so `services.Configure<JobsOptions>(...)` and configuration binding work too. Job classes are registered in DI as scoped services unless you register them yourself, so `ValidateOnBuild` (on in Development) fails host build when a job needs a service that isn't registered.

## Reporting progress

`context.ReportProgressAsync(percent, message)` saves the job's progress, where `IJobClient.GetAsync` and `WaitForCompletionAsync` read it, and shows it in the [monitor](./monitoring):

- Percent is 0 to 100, or null to keep the last value; anything else throws `ArgumentOutOfRangeException`. A null message keeps the last message too.
- Writes to the store are throttled to about four a second, apart from 100 percent; the report in between is saved with the next one, or when the job finishes. Calling it in a loop is cheap.
- A store error doesn't fail the job: it is logged, and the report is saved with the next one.
- The last message stays as the job's `Message` after it succeeds, so a job can report its result, such as a file name.
- A job that reports progress shows as active in the monitor at once; one that doesn't shows after it has run for a second.
- A retried or released job keeps the last attempt's progress, message and error until the next attempt reports its own.
- Progress reaches the store, the monitor and the job's trace span only. To push it to browsers, publish your own event from the job.

`ReportProgressAsync`, `Attempt`, `CorrelationId` and `Headers` come from `IHandlerContext` in the `Foundatio` namespace, which [message handlers](./messaging#reporting-progress) share.

## Enqueue options

```csharp
await jobs.EnqueueAsync(new GenerateReport("csv", 7), new EnqueueOptions
{
    JobId = "report-2026-11",       // idempotent: enqueuing again returns the existing job
    RunAt = DateTimeOffset.UtcNow.AddHours(1),
    Headers = new Dictionary<string, string> { ["tenant"] = "acme" },   // the job reads them from context.Headers
});

var handle = await jobs.EnqueueAsync<CleanupJob>();   // a job without arguments
JobDetails done = await handle.WaitForCompletionAsync(TimeSpan.FromMinutes(1));

await jobs.EnqueueByNameAsync("MyApp.Jobs.CleanupJob");   // the same, by its job name
```

Enqueuing by name suits an admin "run now" endpoint that has only the name from `JobDetails.Name` or `JobNames.Of(type)`, and works from a process that doesn't reference the job class. It is for jobs without arguments: in a process that registers the job, naming one that takes arguments throws.

`GetAsync`, `QueryAsync` and `WaitForCompletionAsync` return `JobDetails`: the job's state, attempt, progress, message, error, timestamps, correlation id and headers. It leaves out the claim token that fences workers and the serialized arguments, so it is safe to return from an API. `GetArguments<TArgs>()` reads the arguments back; it returns null for a job without arguments and for a succeeded job, whose arguments are dropped (see [Retention and memory](#retention-and-memory)).

```csharp
var job = await jobs.GetAsync(id);
var report = job?.GetArguments<GenerateReport>();   // null once the job has succeeded
```

`QueryAsync` lists jobs newest first by state and name; `CountAsync` counts them.

### One at a time per key

`ConcurrencyKey` runs at most one job of that name with that key at a time, across every instance: one reset per project, one sync per account.

```csharp
await jobs.EnqueueAsync(new ResetProjectData(projectId), new EnqueueOptions { ConcurrencyKey = projectId });
```

- A job whose key is held stays queued and doesn't use an attempt or wait for a backoff. It runs as soon as the running one succeeds, fails, is retried, is released at shutdown, or is deleted. Jobs with other keys, and jobs of other names (even with the same key), are not held up.
- A job whose worker crashes or loses its lease keeps its key until it is claimed again, so it runs before the jobs waiting for its key, and the next job waits for it to run to completion somewhere. The worker that lost the lease cancels the job's token first; a handler that ignores its token can still be running when the next job starts. Deleting a running job frees its key at once, while its handler runs until it next renews its lease (within about 5 seconds), or longer if it ignores its token.
- It is enforced by the store when a worker claims a job, so it holds across instances. `JobTypeOptions.MaxConcurrency` limits jobs of a type per instance; use both if you need both.
- Jobs waiting for a key run longest-due first, but a retried or released job goes behind the ones already waiting.

### Deduplicate while waiting

`DeduplicationKey` collapses repeated enqueues of work that hasn't started yet. While a job of that name with that key is waiting for its first run, enqueuing another returns the waiting job's handle instead of creating one:

```csharp
var options = new EnqueueOptions { DeduplicationKey = organizationId };
var first = await jobs.EnqueueAsync(new NotifyOrganization(organizationId), options);
var second = await jobs.EnqueueAsync(new NotifyOrganization(organizationId), options);   // second.Id == first.Id
```

The key is free again once the job starts (or is cancelled or deleted), so work that arrives while a job runs isn't lost: the next enqueue creates a new job. A job enqueued with `Delay` or `RunAt` holds its key until it starts too, so an immediate enqueue with the key returns the delayed job, and that work waits for the delay. A job that is retried or released doesn't take the key back. Give a job both keys to keep at most one running and one waiting per key, for example to refresh a project's stats after every change without running two refreshes at once or queuing a hundred:

```csharp
new EnqueueOptions { ConcurrencyKey = projectId, DeduplicationKey = projectId }
```

### Keys from the arguments

When every job of a type needs its keys, let the arguments choose them, so an enqueue can't forget: implement `IHaveJobKeys` on the arguments type. Every enqueue of them gets the keys, in every process, including one that only enqueues and doesn't register the job, and so do the occurrences of a CRON schedule of them.

```csharp
public record ResetProjectData(string ProjectId) : IHaveJobKeys
{
    string? IHaveJobKeys.ConcurrencyKey => ProjectId;
    string? IHaveJobKeys.DeduplicationKey => ProjectId;
}

await jobs.EnqueueAsync(new ResetProjectData(projectId));   // one running and one waiting per project
```

Implement the members explicitly, as above, so they aren't serialized with the arguments. Each defaults to null, meaning no key, so implement only the one you need. A key set on `EnqueueOptions` wins over the arguments' key, and a blank key throws. The keys live on the arguments rather than on `AddJob`'s options because the process that enqueues often isn't the one that runs the job, and only the arguments type is shared by both. So `IHaveJobKeys` on a job class (one without arguments, an `IJobHandler<TArgs>`, or a legacy `IJob`) throws when you register or enqueue it: pass `EnqueueOptions` for those, and rely on a CRON schedule running one occurrence at a time unless `AllowConcurrent` is set.

`JobId` is different: it keeps the id taken for as long as the job is retained (a day after it succeeds, by default), so it suits "do this exactly once", while `DeduplicationKey` suits "do this at least once after now". The id check comes first when you set both.

There is no API to run a failed job again. A failed or cancelled job keeps its arguments, so enqueue them again; its `JobId` stays taken while the old job is retained, so use a new one:

```csharp
if (await jobs.GetAsync(id) is { State: JobState.Failed } failed && failed.GetArguments<GenerateReport>() is { } arguments)
    await jobs.EnqueueAsync(arguments);
```

Arguments and job names are serialized with `JobsOptions.Serializer`, or the `ISerializer` registered in DI, or a JSON serializer when neither is set. Every process that shares a store must use compatible serializers.

## Tracing and correlation

When an activity is current at enqueue, for example an ASP.NET Core request, a message handler or another job, its W3C trace context is stored with the job as the `traceparent` and `tracestate` headers. The job's `job <name>` activity continues that trace, however long the job waited, so a request and the report job it started show up as one trace. Set `traceparent` in `EnqueueOptions.Headers` to choose the parent yourself.

`CorrelationId` defaults to the correlation id of the message or job being handled, then to `Activity.Current.Id`, as the original queues do.

## Middleware

To run code around every job, such as restoring a tenant or a log scope from the headers it was enqueued with, register middleware instead of giving each job a base class:

```csharp
public sealed class TenantMiddleware(TenantContext tenant) : IJobMiddleware
{
    public Task InvokeAsync(object? arguments, IJobContext context, Func<Task> next, CancellationToken ct)
    {
        tenant.TenantId = context.Headers.GetValueOrDefault("tenant-id");
        return next();
    }
}

services.AddFoundatioJobs(j => j.UseMiddleware<TenantMiddleware>().AddJob<GenerateReportJob>());
// or j.UseMiddleware(async (arguments, context, next, ct) => { ...; await next(); })
```

It runs for every job this process runs, CRON and legacy jobs included, once per attempt, inside the run's DI scope (a middleware class is resolved from it, registered as scoped unless you registered it; a delegate reads it from `context.Services`). Middleware added first runs outermost. Throwing fails the attempt, which is retried by the retry policy; returning without calling `next` skips the job, which then succeeds. `arguments` is null for a job without arguments. Message handlers have their own, `m.UseMiddleware<T>()` with `IMessageMiddleware` ([messaging](./messaging#middleware)), and one class may implement both. The enqueuing side is [outgoing middleware](./messaging#outgoing-middleware) (`j.UseOutgoingMiddleware<T>()` or `m.UseOutgoingMiddleware<T>()`, one registration for both), which can stamp the tenant header on every enqueue from the caller's scope, so a job enqueued in a request or by a message handler gets the same tenant.

## CRON jobs

```csharp
j.AddCronJob<CleanupJob>("0 * * * *");                                  // hourly
j.AddCronJob("0 8 * * MON", new SendDigest("weekly"));                  // with arguments
j.AddCronJob<SyncJob>("*/30 * * * * *", new CronJobOptions              // six fields: seconds first
{
    TimeZone = TimeZoneInfo.FindSystemTimeZoneById("America/Chicago"),
    AllowConcurrent = false,                       // default: skip while the previous run is unfinished
    MisfireThreshold = TimeSpan.FromMinutes(10)    // run a missed occurrence if an instance starts within this of it
});
j.AddCronJob<StackEventCountJob>("*/5 * * * * *", new CronJobOptions   // every 5 seconds
{
    RetainSucceededFor = TimeSpan.Zero             // keep each run only until the occurrence after next is due
});
```

A job that runs every few seconds, like a hosted interval job, can be a CRON job with six fields. Each occurrence is a stored job, so set `RetainSucceededFor` on the schedule: zero keeps each occurrence's job only until the occurrence after next is due plus a minute, which every-5-seconds works out to about 14 jobs at a time instead of 17,280 a day under the default one-day retention. Each occurrence costs a read of the previous one and a create from each instance's scheduler, and a claim and a completion from the worker that runs it, on top of an idle worker polling the store about once a second.

For job classes found by reflection, `AddJob(type)`, `AddCronJob(type, expression)` and `JobNames.Of(type)` do what their generic versions do; schedule a legacy job as `typeof(LegacyJob<>).MakeGenericType(type)`.

`AddCronJob<TJob>` also registers the job, with `CronJobOptions.JobTypeOptions` if you set them. A schedule of arguments, `AddCronJob(expression, arguments)`, doesn't register the job that takes them, so register it with `AddJob` in the process that runs it, and set its options there; setting `JobTypeOptions` on such a schedule throws. A process that runs jobs logs a warning at startup for a schedule whose job it doesn't run, and when it enqueues one (once per job name), since that is usually a forgotten `AddJob`.

A job that no process runs waits forever, so every process that enqueues a job it doesn't run itself, a web app that only enqueues included, checks that something runs it. It follows the first job it enqueues of each name; if that job is still waiting a minute after it was due and no job of that name is running anywhere, it logs a warning naming the job and the job name, and logs again at Information once the job leaves the queue. Once a job of a name is seen to run, the process doesn't check that name again, so the check costs a store read or two per job name per process, and nothing per enqueue. A job waiting for its `ConcurrencyKey` doesn't trigger it, since another job of its name is running. Neither does a delayed job: the check follows the next job enqueued that is due within the minute. Workers kept busy for over a minute by jobs of other names can trigger it too.

Every instance runs the scheduler, and each occurrence becomes exactly one job, so there is no leader to elect. Schedules live in code: change or remove a line and redeploy.

When no instance was running at an occurrence, the first instance to start within `MisfireThreshold` of it (one hour by default) runs it late; only the latest missed occurrence runs. That is for a schedule that has run before. A new schedule, one none of whose jobs is in the store, waits for its next occurrence: deploying an hourly job at 10:30 runs it first at 11:00, not at once for 10:00. A schedule whose jobs have all expired counts as new too. An occurrence's job is kept for its retention or until the occurrence after next is due, whichever is later (see [Retention and memory](#retention-and-memory)), so with `RetainSucceededFor` set short, an outage of about two periods already skips the catch-up of a frequent schedule. An instance tells once, when it starts with an occurrence to catch up, by reading the jobs of the schedule's recent occurrences by id and, if none is kept, its running jobs.

An immediate job, or one with a `Delay`, becomes available by the job store's clock (Redis's or SQL Server's, for those stores), so a producer whose clock is off neither holds its jobs back nor runs them early. `RunAt` and CRON occurrences are absolute times.

A CRON job's `context.ScheduledFor` is the occurrence it runs for, even when it runs late after a misfire, a retry or a shutdown that interrupted it. Use it, not the clock, to choose the window to process, and as the key that makes a repeated run safe. `JobDetails.ScheduledFor` shows the same time; `JobDetails.AvailableAt` is when the job can run next, which a retry moves.

### Schedules that change at runtime

`AddCronJob` schedules live in code. Schedules that are the app's data, created, edited, paused and run from an admin screen, perhaps thousands of them, aren't stored by Foundatio yet. Until they are, keep them in the app's own table and let one code schedule turn the due ones into jobs:

```csharp
// The app's table: Id, Cron, TimeZoneId, Paused, NextRunAt (UTC), and what the job needs, such as ImportId.
public sealed class EnqueueDueSchedulesJob(AppDbContext db, IJobClient jobs) : IJobHandler
{
    public async Task HandleAsync(IJobContext context, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var due = await db.ImportSchedules.Where(s => !s.Paused && s.NextRunAt <= now).OrderBy(s => s.NextRunAt).Take(500).ToListAsync(ct);
        foreach (var schedule in due)
        {
            // Enqueue first, then advance: after a crash in between, the same id is enqueued again and returns the existing job.
            await jobs.EnqueueAsync(new RunImport(schedule.ImportId), new EnqueueOptions
            {
                JobId = $"schedule.{schedule.Id}.{schedule.NextRunAt.UtcDateTime:yyyyMMdd'T'HHmmss'Z'}",
                RunAt = schedule.NextRunAt
            }, ct);

            var zone = TimeZoneInfo.FindSystemTimeZoneById(schedule.TimeZoneId);
            schedule.NextRunAt = CronExpression.Parse(schedule.Cron, CronFormat.IncludeSeconds).GetNextOccurrence(now, zone) ?? DateTimeOffset.MaxValue;
            await db.SaveChangesAsync(ct);
        }
    }
}

j.AddJob<RunImportJob>();
j.AddCronJob<EnqueueDueSchedulesJob>("*/10 * * * * *", new CronJobOptions { RetainSucceededFor = TimeSpan.Zero });
```

- Each pass is one job, and CRON jobs don't overlap by default (`AllowConcurrent = false`), so only one instance reads the table at a time; no leader or row locks are needed.
- The deterministic `JobId` makes each occurrence one job, as `AddCronJob` does, as long as the job is still retained when it is enqueued again. The default retention is a day; don't set `RunImportJob`'s `RetainSucceededFor` to zero.
- Computing the next run from now, not from the occurrence, runs a schedule that was missed during an outage once, late, rather than once per missed occurrence.
- Pause by setting `Paused`, edit by changing `Cron` and recomputing `NextRunAt`, and run now with `jobs.EnqueueAsync(new RunImport(id))`. Health is the app's to check, for example an enabled schedule whose `NextRunAt` is well in the past.
- The CRON parser here is the [Cronos](https://www.nuget.org/packages/Cronos) package, which Foundatio's scheduler is based on; `CronFormat.IncludeSeconds` reads six-field expressions as `AddCronJob` does, `CronFormat.Standard` five-field ones.
- A schedule's runs show in `QueryAsync` and the monitor under the job's name, not the schedule's, and the [CRON health checks](#health-checks) don't cover them.

## Choosing which jobs and schedules a process runs

To run the same app as a web process that only enqueues and workers that each run a group of jobs, register every job and schedule in every process and let `RunJobsWhere` pick when the host starts:

```csharp
j.AddJob<GenerateReportJob>()
 .AddCronJob<CleanupJob>("0 * * * *")
 .AddCronJob<LegacyJob<NightlyExportJob>>("0 2 * * *")
 .RunJobsWhere((sp, job) => job.JobType is { } type
     && sp.GetRequiredService<IOptions<WorkerOptions>>().Value.Groups.Contains(GroupOf(type)));
```

The predicate runs once for each job name and once for each schedule when the host starts, with the app's services, so it can read options and configuration that a test host adds after `AddFoundatioJobs` runs. `job.JobType` is the job class (`NightlyExportJob` for a `LegacyJob<NightlyExportJob>`); a schedule carries the class of the job it enqueues, so a predicate about the class decides a job and its schedules alike. `job.ScheduleName` is set when it is deciding a schedule, and `job.JobType` is null for a schedule of arguments whose job this process doesn't register. Each call adds a condition, and a job or schedule runs when all of them allow it.

A job left out isn't claimed by this process and its options factory isn't called, but it stays known: enqueuing it here doesn't warn, and its jobs wait for a process that runs it. A schedule left out isn't scheduled here, but this process can still read it: `JobsStatus.GetSchedules()` lists every registered schedule with its expression, time zone, next occurrence and `RunsHere`, and `GetScheduleHealthAsync` and the [CRON health check](#health-checks) report on it from the store as they do where it runs. So a web app's admin page can show every schedule without running any. At startup the host logs at Information which jobs and schedules were left out, or that it runs none of them. Under the test harness, a wait for a left-out job says so.

## Existing IJob and JobBase jobs

`AddJob<T>()` and `AddCronJob<T>()` take `IJobHandler` and `IJobHandler<TArgs>` classes, and reject a legacy `IJob`. To run an existing `IJob` or `JobBase` class as a durable job without changing it, wrap it in `LegacyJob<T>`:

```csharp
j.AddLegacyJob<QueueStatsJob>();                          // runs when enqueued
j.AddCronJob<LegacyJob<NightlyReportJob>>("0 2 * * *");   // runs on a schedule

await jobs.EnqueueAsync<LegacyJob<QueueStatsJob>>();
```

`LegacyJob<T>` is named after `T`: its `[Job(Name = "...")]`, or else what `UseJobConventions` gives `T`, or else `T`'s full name (`MyApp.Jobs.CleanupJob`, not the hosted runner's "Cleanup"), so without either, moving `T` to another namespace renames it. Job names allow only letters, digits, `.`, `_` and `-`, so registering a job with `[Job(Name = "Cleanup Data")]` throws; rename it, which a hosted job doesn't mind. A successful `JobResult`'s message becomes the job's message; a failed result fails the job, without a retry, since an `IJob` was never retried (`JobsOptions.DefaultRetryPolicy` doesn't apply; to retry it, set `RetryPolicy` in `AddLegacyJob<T>(new JobTypeOptions { ... })` or `CronJobOptions.JobTypeOptions`); a cancelled result ends the job as cancelled when it was cancelled, and otherwise (a `JobWithLockBase` whose lock is held elsewhere returns one) succeeds with its message without a retry, as the hosted job runner treats it. A legacy job can't reach `IJobContext`, so [convert it](./migrating-to-messaging#converting-an-ijob-or-jobbase) when you can. A job that should run continuously rather than when enqueued stays on `services.AddJob<T>()` from Foundatio.Extensions.Hosting.

## Retention and memory

Finished jobs stay in the store so you can read their results: succeeded jobs for `JobsOptions.RetainSucceededFor` (1 day by default), failed and cancelled jobs for `RetainFailedFor` (7 days). A succeeded job's arguments are dropped when it finishes; failed and cancelled jobs keep theirs so you can see what they were given.

A job type's `JobTypeOptions.RetainSucceededFor` overrides the worker's for its jobs, and a schedule's `CronJobOptions.RetainSucceededFor` overrides both for the jobs it creates. Zero stops reads returning a job once it succeeds, so `WaitForCompletionAsync` can't see the result; use it for jobs nobody reads back. They apply in the process that runs the job, so a schedule's `RetainSucceededFor` takes effect where the schedule is also registered, as `AddCronJob<TJob>` does.

Every retained job takes memory in the store. With a 55-character correlation id, a `traceparent` header and a short message, a succeeded job measured about 1.6 KB in Redis, a failed job with 200 bytes of arguments about 2 KB, and a job in the in-memory store about 1.2 KB. Longer messages, errors and headers add to that. Memory grows with rate × retention: at 10 jobs a second, a day of succeeded jobs is 864,000 jobs, about 1.4 GB in Redis; at 100 a second, about 14 GB. In Redis, all of a store's jobs live on one cluster shard, so size that shard for it. Redis job keys carry no TTL; each process that runs workers deletes the expired ones about once a second, up to 5,000 at a time. Shorten retention for high-volume jobs:

```csharp
j.Configure(o =>
{
    o.RetainSucceededFor = TimeSpan.FromHours(1);
    o.RetainFailedFor = TimeSpan.FromDays(3);
});
```

Each occurrence's job is kept, however short the retention, until the occurrence after next is due, plus a minute for clocks that differ. That is longer than a scheduler could create the occurrence again (only while it is the latest one and within `MisfireThreshold`), and keeps the newest success visible to the [health check](#health-checks) until a newer one could have replaced it. The scheduler stores that time on the job and the store enforces it, so this holds whichever process runs the job and whatever retention it has.

## Startup

Workers and schedulers wait for Foundatio.Extensions.Hosting startup actions (such as migrations) to finish, and do not start if they fail. Implement `IStartupGate` to supply your own condition.

## Health checks

Report message processors, the job worker and the CRON scheduler to .NET health checks. The checks ship in the Foundatio package and need only `Microsoft.Extensions.Diagnostics.HealthChecks`, not ASP.NET Core or Foundatio.Extensions.Hosting. Use them for readiness: errors that last minutes are almost always a broker or store outage, and restarting the process does not fix one.

```csharp
builder.Services.AddHealthChecks()
    .AddFoundatioMessaging(tags: ["ready"])
    .AddFoundatioJobs(tags: ["ready"]);

app.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = check => check.Tags.Contains("ready") });
```

The host fails to start if you add a check without the matching `AddFoundatioMessaging` or `AddFoundatioJobs`.

| What is happening | Reported |
|---|---|
| Waiting for startup actions | Healthy, described as Starting |
| Receiving, claiming and scheduling | Healthy |
| Receive, claim or scheduling errors being retried with backoff | Degraded, with the last error in the description |
| Errors without a success for `unhealthyAfter` (default 5 minutes) | Unhealthy |
| A processor or the worker stopped unexpectedly, or startup failed | Unhealthy |
| The latest send or publish (messaging check), or the latest enqueue (jobs check), threw | Degraded, never worse, until one succeeds |

A handler or job that throws is not a health problem: it is retried, then dead-lettered or failed. The data has an entry per message source (`queue:orders`, `subscription:orders/billing`), for the `worker` (with running jobs per job name) and for the `scheduler`, plus `sends` or `enqueues` while those fail. So a web process that only sends and enqueues reports a broker or store it can't reach; it stays Degraded rather than Unhealthy, since every instance shares the outage and taking them all out of rotation would stop the requests that don't need it. Pass `failureStatus: HealthStatus.Degraded` to report problems without failing the probe (do this if a liveness probe uses the checks), and `name` to rename a check. Your own code can read the same information from `MessagingStatus` and `JobsStatus`.

These checks report what this process is doing. To know that a CRON schedule keeps succeeding, whichever instance runs it, add `AddFoundatioCronJob`. It reads the job store, so every instance reports the same, which a check that remembers when the job last ran in this process can't do once several instances share the schedule. For the same reason, use it for monitoring and alerting, not for readiness or liveness probes: one overdue schedule would take every instance out of rotation, or restart them all, and neither fixes a failing job. Tag it and keep it off the probes' endpoints:

```csharp
builder.Services.AddHealthChecks()
    .AddFoundatioCronJob<StackEventCountJob>(succeededWithin: TimeSpan.FromSeconds(15), tags: ["jobs"])
    .AddFoundatioCronJob("nightly-report", succeededWithin: TimeSpan.FromHours(25), tags: ["jobs"]);

app.MapHealthChecks("/health/jobs", new HealthCheckOptions { Predicate = check => check.Tags.Contains("jobs") });
```

It is Healthy when an occurrence scheduled in the last `succeededWithin` has succeeded, and Degraded when the schedule is overdue (pass `failureStatus` to report something else). An overdue result says why, from the newest occurrence in the window: it failed (with its attempt and error), was cancelled, is still running (since when, on which worker), is queued and never started (no process runs the job), or was never created (no process schedules it); its data carries that occurrence's `latestJobId`, `latestState`, `latestAttempt`, `latestError` and the `nextDue` time. `AddFoundatioCronJob<TJob>` checks the schedule `AddCronJob<TJob>` adds without a `CronJobOptions.Name`; for a legacy job, `TJob` and `LegacyJob<TJob>` both work, and for `AddCronJob(expression, arguments)`, the arguments type and the `IJobHandler<TArgs>` class that handles them both work. For a schedule you named, pass its `CronJobOptions.Name`. `JobNames.Of<TJob>()` returns a job's name, by the same rules (without [job conventions](#naming-jobs), which it doesn't know); a class that handles several arguments types throws, since each is a job of its own.

Make `succeededWithin` longer than the longest time between occurrences plus the job's longest run: 15 seconds for a schedule every 5 seconds, 65 minutes for an hourly one, 25 hours for a daily one, 73 hours for one on weekdays only. The host fails to start when this process doesn't register the schedule (registering it and leaving it out with `RunJobsWhere` is enough), or when the window isn't longer than the schedule's longest gap between occurrences, which would report it overdue while it waits for the next one. That gap is read over the next year, daylight saving time included: a daily schedule in a zone that changes its clocks has a 25 hour gap once a year, so give it 26 hours.

A new schedule is not overdue: on a fresh job store (a first deployment, or a restart with the in-memory store) an hourly or daily schedule reports Healthy, described as new, instead of failing until its first occurrence. The check fails only when the schedule has been known for at least `succeededWithin`, by this process since it set up its jobs or by the store since the oldest of the schedule's jobs it keeps, or when one of its jobs failed or was cancelled. So once a schedule has history, a replica that restarts reports what the others do. The exception is an instance that starts after all of the schedule's jobs have expired: it treats the schedule as new until it has run for `succeededWithin`.

An occurrence's job is kept, whatever its `RetainSucceededFor` (even zero), until the occurrence after next is due, so the newest success stays in the store until a newer one could have replaced it, and the check works for frequent schedules that keep no history. A run that takes longer than the time between occurrences can outlast that, so give such a schedule a `RetainSucceededFor` of at least `succeededWithin`. The check reads the newest occurrences' jobs by id, one or two reads while the schedule succeeds, so other jobs of the same name don't affect it. Your own code can call `JobsStatus.GetScheduleHealthAsync(scheduleName, succeededWithin)` for the same answer: the last success, the newest occurrence's job in whatever state (`LatestOccurrence`: queued, running, failed or succeeded), when the next occurrence is due, and whether the schedule is new or overdue. Both work in any process that registers the schedule, including one that [doesn't run it](#choosing-which-jobs-and-schedules-a-process-runs).

## Testing

Unit test a job with `TestJobContext`:

```csharp
using Foundatio.Testing;                // TestJobContext, AddFoundatioTestHarness

var context = new TestJobContext();
await new GenerateReportJob(fakeReports).HandleAsync(new GenerateReport("pdf", 2), context, CancellationToken.None);
Assert.Equal(100, context.Progress);
```

To unit test code that enqueues jobs, mock `IJobClient` and return a `JobHandle` you create:

```csharp
var jobs = new Mock<IJobClient>();
jobs.Setup(j => j.EnqueueAsync(It.IsAny<GenerateReport>(), null, default)).ReturnsAsync(new JobHandle("job-1", jobs.Object));
```

With [`AddFoundatioTestHarness()`](./messaging#testing), jobs your app enqueues run on an in-memory store, and every finished run is recorded with its arguments, status, attempt, error, message and `Progress`:

```csharp
await jobs.EnqueueAsync(new GenerateReport("pdf", 2));
var run = Assert.Single(await harness.WaitForJobAsync<GenerateReport>());
Assert.Equal(JobState.Succeeded, run.State);

// CRON schedules only run when a test triggers them
await harness.TriggerCronJobAsync<CleanupJob>();
Assert.Equal(JobState.Succeeded, Assert.Single(await harness.WaitForJobAsync<CleanupJob>()).State);
```

To check a job is queued before it runs, or to run a chain of jobs one step at a time, pause processing and run what is pending, as the [message testing guide](./messaging#running-work-step-by-step) shows:

```csharp
builder.Services.AddFoundatioTestHarness(o => { o.StartPaused = true; o.RetryDelay = TimeSpan.Zero; });

await jobs.EnqueueAsync(new GenerateReport("pdf", 2));
Assert.Equal(1, await jobs.CountAsync(JobState.Queued));
var processed = await harness.ProcessPendingAsync<GenerateReport>();   // runs it, and its retries, now
Assert.Equal(JobState.Succeeded, processed.JobRuns.Last().State);
```

`WaitForJobAsync` returns runs that finished (succeeded, failed or cancelled), so check `State`. It takes the arguments type, the job class or, for a legacy job, `LegacyJob<T>` or `T`. `WaitForIdleAsync` also waits for queued jobs that nothing in the app runs, and its timeout names them, so a forgotten `AddJob` fails the test instead of passing it. `JobRuns` also lists runs that will be retried, with `State` `Queued`. Each run carries the job's `Headers` and `CorrelationId`, so a test can check what [outgoing middleware](./messaging#outgoing-middleware) stamped on an enqueue. Schedules do not fire on their own under the harness, since an occurrence coming due during a test, or caught up at startup, would make tests depend on the time of day. `Reset()` clears `JobRuns` along with the messages, so a wait in one test doesn't return a run from the test before.
