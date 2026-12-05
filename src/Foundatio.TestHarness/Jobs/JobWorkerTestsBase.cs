using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Foundatio.Jobs;
using Foundatio.Jobs.Store;
using Foundatio.Resilience;
using Foundatio.Xunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Foundatio.Tests.Jobs;

/// <summary>
/// Runs Foundatio's job workers and CRON scheduler on a store, as apps do: what <see cref="JobStoreTestsBase"/> checks
/// one call at a time, end to end, on the store's own clock. Derive from it and implement <see cref="CreateStore"/>,
/// returning a store whose jobs no other test sees (for example a new key prefix or schema per call), since the jobs
/// here have fixed names and ids.
/// </summary>
[Experimental(ProviderApi.DiagnosticId, UrlFormat = ProviderApi.UrlFormat)]
public abstract class JobWorkerTestsBase : TestWithLoggingBase
{
    private readonly WorkerProbe _probe = new();
    private IJobStore? _store;

    /// <summary>Creates the suite, logging to <paramref name="output"/>.</summary>
    protected JobWorkerTestsBase(ITestOutputHelper output) : base(output)
    {
    }

    /// <summary>Creates a store no other test shares. Every host of a test uses the one store it returns.</summary>
    protected abstract IJobStore CreateStore();

    /// <summary>How long a test waits for a job to finish.</summary>
    protected virtual TimeSpan CompletionTimeout => TimeSpan.FromSeconds(20);

    /// <summary>The store the test's hosts share, created by <see cref="CreateStore"/> on first use.</summary>
    protected IJobStore Store => _store ??= CreateStore();

    /// <summary>An enqueued job runs once, records its progress and message, and drops its arguments.</summary>
    [Fact]
    public async Task Enqueue_RunsTheJobAndRecordsItsProgress()
    {
        await using var host = await StartAsync(j => j.AddJob<ReportJob>());

        var handle = await host.Jobs.EnqueueAsync(new Report("orders"), cancellationToken: TestCancellationToken);
        var job = await handle.WaitForCompletionAsync(CompletionTimeout, TestCancellationToken);

        Assert.Equal((JobState.Succeeded, 1, 100), (job.State, job.Attempt, job.Progress));
        Assert.Equal("reported orders", job.Message);
        Assert.Null(job.GetArguments<Report>());
    }

    /// <summary>
    /// On a store that notifies, an idle worker starts a job another process enqueues without waiting for its next poll.
    /// A store that returns no subscription from <see cref="IJobStore.SubscribeToWorkAsync"/> is polled, and passes.
    /// </summary>
    [Fact]
    public async Task EnqueueFromAnotherProcess_WhenTheStoreNotifies_StartsWithoutWaitingForAPoll()
    {
        var probe = await Store.SubscribeToWorkAsync([JobNames.Of<ReportJob>()], () => { }, TestCancellationToken);
        if (probe is null)
            return;
        await probe.DisposeAsync();

        await using var worker = await StartAsync(j => j.Configure(o => o.PollInterval = TimeSpan.FromMinutes(1)).AddJob<ReportJob>());
        await using var producer = await StartAsync(j => j.AddJob<ReportJob>(), startWorkers: false);
        // Long enough for the idle worker's wait between polls to have grown to seconds.
        await Task.Delay(TimeSpan.FromSeconds(3), TestCancellationToken);

        var enqueued = DateTimeOffset.UtcNow;
        var handle = await producer.Jobs.EnqueueAsync(new Report("orders"), cancellationToken: TestCancellationToken);
        var job = await handle.WaitForCompletionAsync(CompletionTimeout, TestCancellationToken);

        Assert.Equal(JobState.Succeeded, job.State);
        Assert.True(job.StartedAt - enqueued < TimeSpan.FromSeconds(1), $"The job started {job.StartedAt - enqueued} after it was enqueued.");
    }

    /// <summary>A failing job is retried with the type's policy until its attempts run out, then fails with the last error.</summary>
    [Fact]
    public async Task FailingJob_IsRetriedThenFails()
    {
        await using var host = await StartAsync(j => j.AddJob<FlakyJob>(new JobTypeOptions { RetryPolicy = new RetryPolicy { MaxAttempts = 3, Delay = RetryPolicy.FixedDelay(TimeSpan.FromMilliseconds(50)) } }));

        var failed = await host.Jobs.EnqueueAsync(new Flaky(FailTimes: 10), cancellationToken: TestCancellationToken);
        var recovered = await host.Jobs.EnqueueAsync(new Flaky(FailTimes: 1), cancellationToken: TestCancellationToken);

        var job = await failed.WaitForCompletionAsync(CompletionTimeout, TestCancellationToken);
        Assert.Equal((JobState.Failed, 3), (job.State, job.Attempt));
        Assert.Contains("failure 3", job.Error);
        Assert.Equal(new Flaky(10), job.GetArguments<Flaky>());
        job = await recovered.WaitForCompletionAsync(CompletionTimeout, TestCancellationToken);
        Assert.Equal((JobState.Succeeded, 2, (string?)null), (job.State, job.Attempt, job.Error));
    }

    /// <summary>Cancelling a running job signals its token and ends it cancelled; a queued one never runs.</summary>
    [Fact]
    public async Task Cancel_EndsARunningJobAndStopsAQueuedOne()
    {
        await using var host = await StartAsync(j => j.Configure(o => o.LeaseDuration = TimeSpan.FromSeconds(2)).AddJob<WaitJob>());
        var running = await host.Jobs.EnqueueAsync(new Wait(), cancellationToken: TestCancellationToken);
        var queued = await host.Jobs.EnqueueAsync(new Wait(), new EnqueueOptions { Delay = TimeSpan.FromMinutes(5) }, TestCancellationToken);
        await _probe.Started.Task.WaitAsync(CompletionTimeout, TestCancellationToken);

        Assert.True(await running.CancelAsync(TestCancellationToken));
        Assert.True(await queued.CancelAsync(TestCancellationToken));

        Assert.Equal(JobState.Cancelled, (await running.WaitForCompletionAsync(CompletionTimeout, TestCancellationToken)).State);
        Assert.Equal((JobState.Cancelled, 0), await StateAndAttemptAsync(queued));
        Assert.False(await queued.CancelAsync(TestCancellationToken));
    }

    /// <summary>Jobs running several leases long keep their leases, by renewal, and succeed on their first attempt.</summary>
    [Fact]
    public async Task JobsRunningSeveralLeasesLong_KeepTheirLeasesAndSucceedOnTheFirstAttempt()
    {
        await using var host = await StartAsync(j => j.Configure(o =>
        {
            o.LeaseDuration = TimeSpan.FromSeconds(1);
            o.MaxConcurrency = 4;
        }).AddJob<LingerJob>());

        var handles = new List<JobHandle>();
        for (int i = 0; i < 4; i++)
            handles.Add(await host.Jobs.EnqueueAsync(new Linger(3000), cancellationToken: TestCancellationToken));

        foreach (var handle in handles)
            Assert.Equal((JobState.Succeeded, 1), await StateAndAttemptAsync(handle));
        Assert.Equal(4, _probe.PeakConcurrency);
    }

    /// <summary>A host shutting down releases its running jobs without using an attempt, and another host runs them.</summary>
    [Fact]
    public async Task Shutdown_ReleasesRunningJobsToAnotherHostWithoutUsingAnAttempt()
    {
        var first = await StartAsync(j => j.Configure(o => o.ShutdownTimeout = TimeSpan.FromMilliseconds(100)).AddJob<WaitJob>());
        var handle = await first.Jobs.EnqueueAsync(new Wait(CompleteOnSecondRun: true), cancellationToken: TestCancellationToken);
        await _probe.Started.Task.WaitAsync(CompletionTimeout, TestCancellationToken);

        await first.DisposeAsync();
        Assert.Equal((JobState.Queued, 0), ((await handle.GetAsync(TestCancellationToken))!.State, (await handle.GetAsync(TestCancellationToken))!.Attempt));

        await using var second = await StartAsync(j => j.AddJob<WaitJob>());
        Assert.Equal((JobState.Succeeded, 1), await StateAndAttemptAsync(handle));
    }

    /// <summary>A job whose worker died is run again by another once its lease runs out on the store's clock.</summary>
    [Fact]
    public async Task JobOfAWorkerThatDied_RunsAgainOnceItsLeaseExpires()
    {
        await using var host = await StartAsync(j => j.AddJob<ReportJob>(), startWorkers: false);
        var handle = await host.Jobs.EnqueueAsync(new Report("orphan"), cancellationToken: TestCancellationToken);
        string name = (await handle.GetAsync(TestCancellationToken))!.Name;
        var dead = await Store.ClaimOneAsync(new JobClaimRequest { Names = [name], WorkerId = "dead", LeaseDuration = TimeSpan.FromSeconds(1) }, TestCancellationToken);
        Assert.Equal(handle.Id, dead?.Id);

        await host.StartWorkersAsync(TestCancellationToken);

        var job = await handle.WaitForCompletionAsync(CompletionTimeout, TestCancellationToken);
        Assert.Equal((JobState.Succeeded, 2), (job.State, job.Attempt));
        Assert.False(await Store.CompleteAsync(handle.Id, dead!.ClaimToken!, JobCompletion.Failed(TimeSpan.FromMinutes(1), "late"), TestCancellationToken));
    }

    /// <summary>Two hosts draining one backlog run every job once.</summary>
    [Fact]
    public async Task TwoHosts_DrainingABacklog_RunEachJobOnce()
    {
        await using var first = await StartAsync(j => j.Configure(o => o.MaxConcurrency = 4).AddJob<CountJob>(), startWorkers: false);
        var handles = new List<JobHandle>();
        for (int i = 0; i < 60; i++)
            handles.Add(await first.Jobs.EnqueueAsync(new Count(i), cancellationToken: TestCancellationToken));

        await first.StartWorkersAsync(TestCancellationToken);
        await using var second = await StartAsync(j => j.Configure(o => o.MaxConcurrency = 4).AddJob<CountJob>());
        foreach (var handle in handles)
            Assert.Equal((JobState.Succeeded, 1), await StateAndAttemptAsync(handle));

        Assert.Equal(Enumerable.Range(0, 60), _probe.Counted.Order());
    }

    /// <summary>Jobs sharing a concurrency key run one at a time, across hosts, in the order they were enqueued, without using attempts.</summary>
    [Fact]
    public async Task ConcurrencyKey_RunsOneJobPerKeyAtATimeAcrossHosts()
    {
        await using var first = await StartAsync(j => j.Configure(o => o.MaxConcurrency = 4).AddJob<KeyedJob>(), startWorkers: false);
        var handles = new List<JobHandle>();
        for (int i = 0; i < 4; i++)
        {
            foreach (string key in new[] { "a", "b" })
                handles.Add(await first.Jobs.EnqueueAsync(new Keyed(key, i), new EnqueueOptions { ConcurrencyKey = key }, TestCancellationToken));
        }

        await first.StartWorkersAsync(TestCancellationToken);
        await using var second = await StartAsync(j => j.Configure(o => o.MaxConcurrency = 4).AddJob<KeyedJob>());
        foreach (var handle in handles)
            Assert.Equal((JobState.Succeeded, 1), await StateAndAttemptAsync(handle));

        Assert.Equal(1, _probe.PeakFor("a"));
        Assert.Equal(1, _probe.PeakFor("b"));
        Assert.Equal([0, 1, 2, 3], _probe.Order("a"));
        Assert.Equal([0, 1, 2, 3], _probe.Order("b"));
    }

    /// <summary>A deduplication key returns the waiting job until it starts, then creates a new one.</summary>
    [Fact]
    public async Task DeduplicationKey_ReturnsTheWaitingJobUntilItStarts()
    {
        await using var host = await StartAsync(j => j.AddJob<ReportJob>(), startWorkers: false);
        var options = new EnqueueOptions { DeduplicationKey = "daily" };

        var first = await host.Jobs.EnqueueAsync(new Report("first"), options, TestCancellationToken);
        var duplicate = await host.Jobs.EnqueueAsync(new Report("second"), options, TestCancellationToken);
        Assert.Equal(first.Id, duplicate.Id);

        await host.StartWorkersAsync(TestCancellationToken);
        Assert.Equal((JobState.Succeeded, 1), await StateAndAttemptAsync(first));
        var next = await host.Jobs.EnqueueAsync(new Report("third"), options, TestCancellationToken);
        Assert.NotEqual(first.Id, next.Id);
        Assert.Equal((JobState.Succeeded, 1), await StateAndAttemptAsync(next));
    }

    /// <summary>A delayed job doesn't start before its delay, timed by the store.</summary>
    [Fact]
    public async Task DelayedJob_DoesNotRunEarly()
    {
        await using var host = await StartAsync(j => j.AddJob<ReportJob>());
        var started = DateTimeOffset.UtcNow;

        var handle = await host.Jobs.EnqueueAsync(new Report("soon"), new EnqueueOptions { Delay = TimeSpan.FromSeconds(1.5) }, TestCancellationToken);
        var job = await handle.WaitForCompletionAsync(CompletionTimeout, TestCancellationToken);

        Assert.Equal(JobState.Succeeded, job.State);
        Assert.True(job.StartedAt - started >= TimeSpan.FromSeconds(1.2), $"Started after {job.StartedAt - started}.");
    }

    /// <summary>Schedulers of two instances create one job per CRON occurrence, under its deterministic id, and a worker runs it.</summary>
    [Fact]
    public async Task Cron_CreatesOneJobPerOccurrenceAcrossInstances()
    {
        await using var first = await StartAsync(j => j.AddCronJob<TickJob>("*/5 * * * *", new CronJobOptions { AllowConcurrent = true }), startWorkers: false);
        await using var second = await StartAsync(j => j.AddCronJob<TickJob>("*/5 * * * *", new CronJobOptions { AllowConcurrent = true }), startWorkers: false);
        var schedulers = new[] { first.CreateScheduler(), second.CreateScheduler() };
        var midnight = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        await Parallel.ForEachAsync(schedulers, TestCancellationToken, async (scheduler, token) =>
        {
            await scheduler.RunDueAsync(midnight, token);
            await scheduler.RunDueAsync(midnight.AddMinutes(2), token);
            await scheduler.RunDueAsync(midnight.AddMinutes(5), token);
        });

        var jobs = (await first.Jobs.QueryAsync(cancellationToken: TestCancellationToken)).Jobs;
        Assert.Equal(["cron:worker-suite.tick:20260101T000000Z", "cron:worker-suite.tick:20260101T000500Z"], jobs.Select(j => j.Id).Order(StringComparer.Ordinal));
        Assert.All(jobs, j => Assert.Equal("worker-suite.tick", j.ScheduleName));

        // Starting the host starts its scheduler too, which may catch up the schedule's latest real occurrence as a third job.
        await first.StartWorkersAsync(TestCancellationToken);
        foreach (var job in jobs)
            Assert.Equal((JobState.Succeeded, 1), await StateAndAttemptAsync(new JobHandle(job.Id, first.Jobs)));
        Assert.InRange(_probe.Ticks, 2, 3);
    }

    private async Task<(JobState State, int Attempt)> StateAndAttemptAsync(JobHandle handle)
    {
        var job = await handle.WaitForCompletionAsync(CompletionTimeout, TestCancellationToken);
        return (job.State, job.Attempt);
    }

    private async Task<WorkerHost> StartAsync(Action<FoundatioJobsBuilder> configure, bool startWorkers = true)
    {
        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(Log);
        services.AddSingleton(typeof(ILogger<>), typeof(Logger<>));
        services.AddSingleton(_probe);
        services.AddFoundatioJobs(j =>
        {
            j.UseStore(Store).Configure(o =>
            {
                o.ShutdownTimeout = TimeSpan.FromSeconds(5);
                o.PollInterval = TimeSpan.FromMilliseconds(200);
            });
            configure(j);
        });

        var host = new WorkerHost(services.BuildServiceProvider());
        if (startWorkers)
            await host.StartWorkersAsync(TestCancellationToken);

        return host;
    }

    private sealed class WorkerHost(ServiceProvider services) : IAsyncDisposable
    {
        private readonly List<IHostedService> _started = [];

        public IJobClient Jobs => services.GetRequiredService<IJobClient>();

        public JobScheduler CreateScheduler() => new(services.GetRequiredService<JobsRuntime>(), services.GetRequiredService<JobClient>());

        public async Task StartWorkersAsync(CancellationToken cancellationToken)
        {
            foreach (var service in services.GetServices<IHostedService>())
            {
                await service.StartAsync(cancellationToken);
                _started.Add(service);
            }
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var service in Enumerable.Reverse(_started))
                await service.StopAsync(CancellationToken.None);

            _started.Clear();
            await services.DisposeAsync();
        }
    }

    /// <summary>What the suite's jobs saw, shared by every host of a test.</summary>
    public sealed class WorkerProbe
    {
        private readonly ConcurrentDictionary<string, int> _running = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, int> _peaks = new(StringComparer.Ordinal);
        private readonly ConcurrentQueue<(string Key, int Sequence)> _order = new();
        private int _concurrent;
        private int _peak;
        private int _ticks;

        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ConcurrentBag<int> Counted { get; } = [];
        public int RunCount;
        public int PeakConcurrency => Volatile.Read(ref _peak);
        public int Ticks => Volatile.Read(ref _ticks);

        public void Tick() => Interlocked.Increment(ref _ticks);

        public int PeakFor(string key) => _peaks.GetValueOrDefault(key);

        public int[] Order(string key) => _order.Where(o => o.Key == key).Select(o => o.Sequence).ToArray();

        public IDisposable Enter(string key = "")
        {
            int now = Interlocked.Increment(ref _concurrent);
            UpdatePeak(ref _peak, now);
            int forKey = _running.AddOrUpdate(key, 1, (_, count) => count + 1);
            _peaks.AddOrUpdate(key, forKey, (_, peak) => Math.Max(peak, forKey));
            return new Exit(this, key);
        }

        public void Record(string key, int sequence) => _order.Enqueue((key, sequence));

        private static void UpdatePeak(ref int peak, int value)
        {
            int current;
            while (value > (current = Volatile.Read(ref peak)) && Interlocked.CompareExchange(ref peak, value, current) != current)
            {
            }
        }

        private sealed class Exit(WorkerProbe probe, string key) : IDisposable
        {
            public void Dispose()
            {
                probe._running.AddOrUpdate(key, 0, (_, count) => count - 1);
                Interlocked.Decrement(ref probe._concurrent);
            }
        }
    }

    [Job(Name = "worker-suite.report")]
    public record Report(string Name);

    [Job(Name = "worker-suite.flaky")]
    public record Flaky(int FailTimes);

    [Job(Name = "worker-suite.wait")]
    public record Wait(bool CompleteOnSecondRun = false);

    [Job(Name = "worker-suite.linger")]
    public record Linger(int Milliseconds);

    [Job(Name = "worker-suite.count")]
    public record Count(int Number);

    [Job(Name = "worker-suite.keyed")]
    public record Keyed(string Key, int Sequence);

    public sealed class ReportJob : IJobHandler<Report>
    {
        public async Task HandleAsync(Report arguments, IJobContext context, CancellationToken cancellationToken)
        {
            await context.ReportProgressAsync(50, "halfway", cancellationToken);
            await context.ReportProgressAsync(100, $"reported {arguments.Name}", cancellationToken);
        }
    }

    public sealed class FlakyJob : IJobHandler<Flaky>
    {
        public Task HandleAsync(Flaky arguments, IJobContext context, CancellationToken cancellationToken)
        {
            if (context.Attempt <= arguments.FailTimes)
                throw new InvalidOperationException($"failure {context.Attempt}");

            return Task.CompletedTask;
        }
    }

    public sealed class WaitJob(WorkerProbe probe) : IJobHandler<Wait>
    {
        public async Task HandleAsync(Wait arguments, IJobContext context, CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref probe.RunCount) > 1 && arguments.CompleteOnSecondRun)
                return;

            probe.Started.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }
    }

    public sealed class LingerJob(WorkerProbe probe) : IJobHandler<Linger>
    {
        public async Task HandleAsync(Linger arguments, IJobContext context, CancellationToken cancellationToken)
        {
            using var _ = probe.Enter();
            await Task.Delay(arguments.Milliseconds, cancellationToken);
        }
    }

    public sealed class CountJob(WorkerProbe probe) : IJobHandler<Count>
    {
        public Task HandleAsync(Count arguments, IJobContext context, CancellationToken cancellationToken)
        {
            probe.Counted.Add(arguments.Number);
            return Task.CompletedTask;
        }
    }

    public sealed class KeyedJob(WorkerProbe probe) : IJobHandler<Keyed>
    {
        public async Task HandleAsync(Keyed arguments, IJobContext context, CancellationToken cancellationToken)
        {
            using var _ = probe.Enter(arguments.Key);
            probe.Record(arguments.Key, arguments.Sequence);
            await Task.Delay(100, cancellationToken);
        }
    }

    [Job(Name = "worker-suite.tick")]
    public sealed class TickJob(WorkerProbe probe) : IJobHandler
    {
        public Task HandleAsync(IJobContext context, CancellationToken cancellationToken)
        {
            probe.Tick();
            return Task.CompletedTask;
        }
    }
}
