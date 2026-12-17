using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Foundatio.Caching;
using Foundatio.Extensions.Hosting.Jobs;
using Foundatio.Jobs;
using Foundatio.Messaging;
using Foundatio.Xunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Foundatio.Tests.Hosting;

public class ScheduledJobTests : TestWithLoggingBase
{
    public ScheduledJobTests(ITestOutputHelper output) : base(output)
    {
    }

    [Fact]
    public async Task StartAsync_DistributedJobFactoryThrows_NextOccurrenceStillRuns()
    {
        // Arrange
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2024, 1, 1, 0, 0, 5, TimeSpan.Zero));
        var job = new CountingJob();
        int factoryCalls = 0;
        using var host = BuildHost(timeProvider, new InMemoryCacheClient(o => o.LoggerFactory(Log)), new InMemoryMessageBus(), _ =>
        {
            if (Interlocked.Increment(ref factoryCalls) == 2)
                throw new InvalidOperationException("Job factory failed");

            return job;
        }, "*/10 * * * * *", "factory-throws-job", distributed: true);
        var jobManager = host.Services.GetRequiredService<JobManager>();

        // Act
        await host.StartAsync(TestCancellationToken);
        try
        {
            await AdvanceAsync(timeProvider, TimeSpan.FromSeconds(1), 25);
        }
        finally
        {
            await host.StopAsync(TestCancellationToken);
        }

        // Assert — the failed :20 occurrence does not stop the :30 occurrence from running
        Assert.Equal(2, job.RunCount);
        var history = jobManager.GetJobStatus("factory-throws-job").History!;
        Assert.Equal(3, history.Count);
        Assert.Contains(history, h => h.Scheduled == new DateTime(2024, 1, 1, 0, 0, 20, DateTimeKind.Utc) && !h.Success);
    }

    [Fact]
    public async Task StartAsync_DistributedJobStillRunningElsewhere_RechecksOncePerOccurrence()
    {
        // Arrange
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2024, 1, 1, 0, 0, 5, TimeSpan.Zero));
        var cache = new InMemoryCacheClient(o => o.LoggerFactory(Log));
        var messageBus = new InMemoryMessageBus();
        var job = new BlockingJob();
        using var host1 = BuildHost(timeProvider, cache, messageBus, _ => job, "0 */15 * * * *", "blocked-job", distributed: true);
        using var host2 = BuildHost(timeProvider, cache, messageBus, _ => job, "0 */15 * * * *", "blocked-job", distributed: true);
        await host1.StartAsync(TestCancellationToken);
        await host2.StartAsync(TestCancellationToken);

        try
        {
            // the 00:15 run starts on one instance and keeps running, so the 00:30 occurrence is due but blocked on both
            await AdvanceUntilAsync(timeProvider, TimeSpan.FromSeconds(30), () => job.RunCount == 1, maxSteps: 40);
            await AdvanceAsync(timeProvider, TimeSpan.FromSeconds(30), 30);
            long callsBeforeBlockedWindow = cache.Calls;

            // Act — the missed occurrence stays past due for about five minutes before the schedule moves on
            await AdvanceAsync(timeProvider, TimeSpan.FromSeconds(1), 240);
            long callsDuringBlockedWindow = cache.Calls - callsBeforeBlockedWindow;
            int runsWhileBlocked = job.RunCount;

            job.Release();
            await AdvanceUntilAsync(timeProvider, TimeSpan.FromSeconds(1), () => job.RunCount == 2, maxSteps: 900);

            // Assert — the blocked occurrence is rechecked about once a minute instead of every few seconds, and runs once the job is free
            Assert.Equal(1, runsWhileBlocked);
            Assert.InRange(callsDuringBlockedWindow, 1, 100);
        }
        finally
        {
            job.Release();
            await host2.StopAsync(TestCancellationToken);
            await host1.StopAsync(TestCancellationToken);
        }
    }

    [Fact]
    public async Task StartAsync_DistributedSubMinuteJob_TwoInstancesRunEachOccurrenceOnce()
    {
        // Arrange
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2024, 1, 1, 0, 0, 5, TimeSpan.Zero));
        var cache = new InMemoryCacheClient(o => o.LoggerFactory(Log));
        var messageBus = new InMemoryMessageBus();
        var job = new CountingJob();
        using var host1 = BuildHost(timeProvider, cache, messageBus, _ => job, "*/10 * * * * *", "sub-minute-job", distributed: true);
        using var host2 = BuildHost(timeProvider, cache, messageBus, _ => job, "*/10 * * * * *", "sub-minute-job", distributed: true);

        // Act
        await host1.StartAsync(TestCancellationToken);
        await host2.StartAsync(TestCancellationToken);
        try
        {
            await AdvanceAsync(timeProvider, TimeSpan.FromSeconds(1), 30);
        }
        finally
        {
            await host2.StopAsync(TestCancellationToken);
            await host1.StopAsync(TestCancellationToken);
        }

        // Assert — the :10, :20 and :30 occurrences each run exactly once across both instances
        Assert.Equal(3, job.RunCount);
        var scheduled = new[] { host1, host2 }
            .SelectMany(h => h.Services.GetRequiredService<JobManager>().GetJobStatus("sub-minute-job").History!)
            .Select(h => h.Scheduled)
            .Distinct()
            .Order()
            .ToArray();
        Assert.Equal([
            new DateTime(2024, 1, 1, 0, 0, 10, DateTimeKind.Utc),
            new DateTime(2024, 1, 1, 0, 0, 20, DateTimeKind.Utc),
            new DateTime(2024, 1, 1, 0, 0, 30, DateTimeKind.Utc)
        ], scheduled);
    }

    [Fact]
    public async Task StartAsync_WhenObservingOnly_ChecksSchedulesOncePerMinute()
    {
        // Arrange
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2024, 1, 1, 0, 0, 30, TimeSpan.Zero));
        var cache = new InMemoryCacheClient(o => o.LoggerFactory(Log));
        var job = new CountingJob();
        using var host = BuildHost(timeProvider, cache, new InMemoryMessageBus(), _ => job, "* * * * *", "observed-job", runJobs: false);

        // Act — the job never runs here, so its next run stays in the past after 00:01:00
        await host.StartAsync(TestCancellationToken);
        try
        {
            await AdvanceAsync(timeProvider, TimeSpan.FromSeconds(1), 150);
        }
        finally
        {
            await host.StopAsync(TestCancellationToken);
        }

        // Assert — the scheduler keeps its one minute cadence instead of polling the cache every second
        Assert.Equal(0, job.RunCount);
        Assert.InRange(cache.Calls, 1, 10);
    }

    [Fact]
    public async Task StartAsync_WithEverySecondMacro_RunsEachSecond()
    {
        // Arrange
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var job = new CountingJob();
        using var host = BuildHost(timeProvider, job, "@every_second", "every-second-job");
        var jobManager = host.Services.GetRequiredService<JobManager>();

        // Act
        await host.StartAsync(TestCancellationToken);
        try
        {
            await AdvanceUntilAsync(timeProvider, TimeSpan.FromSeconds(1), () => job.RunCount >= 3);
        }
        finally
        {
            await host.StopAsync(TestCancellationToken);
        }

        // Assert — the macro runs every second, with no occurrence skipped between runs
        var scheduled = jobManager.GetJobStatus("every-second-job").History!.Select(h => h.Scheduled!.Value).Order().Take(3).ToArray();
        Assert.Equal(3, scheduled.Length);
        Assert.Equal(TimeSpan.FromSeconds(1), scheduled[1] - scheduled[0]);
        Assert.Equal(TimeSpan.FromSeconds(1), scheduled[2] - scheduled[1]);
    }

    [Fact]
    public async Task StartAsync_WithFiveFieldSchedule_IsUnaffected()
    {
        // Arrange
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2024, 1, 1, 0, 0, 30, TimeSpan.Zero));
        var job = new CountingJob();
        using var host = BuildHost(timeProvider, job, "*/5 * * * *", "five-field-job");
        var jobManager = host.Services.GetRequiredService<JobManager>();

        // Act
        await host.StartAsync(TestCancellationToken);
        try
        {
            await AdvanceUntilAsync(timeProvider, TimeSpan.FromSeconds(1), () => jobManager.GetJobStatus("five-field-job").History!.Count == 1, maxSteps: 400);
        }
        finally
        {
            await host.StopAsync(TestCancellationToken);
        }

        // Assert — the first and only run so far is at the 5 minute mark
        var status = jobManager.GetJobStatus("five-field-job");
        Assert.Single(status.History!);
        Assert.Equal(new DateTime(2024, 1, 1, 0, 5, 0, DateTimeKind.Utc), status.History![0].Scheduled);
    }

    [Fact]
    public async Task StartAsync_WithSixFieldSchedule_RunsAtScheduledSecond()
    {
        // Arrange
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var job = new CountingJob();
        using var host = BuildHost(timeProvider, job, "10 * * * * *", "second-precision-job");
        var jobManager = host.Services.GetRequiredService<JobManager>();

        // Act
        await host.StartAsync(TestCancellationToken);
        try
        {
            await AdvanceUntilAsync(timeProvider, TimeSpan.FromSeconds(1), () => jobManager.GetJobStatus("second-precision-job").History!.Count == 1);

            // Assert
            var status = jobManager.GetJobStatus("second-precision-job");
            Assert.Equal(new DateTime(2024, 1, 1, 0, 0, 10, DateTimeKind.Utc), status.History![0].Scheduled);

            // Act — runs again on the next minute at the same second
            await AdvanceUntilAsync(timeProvider, TimeSpan.FromSeconds(1), () => jobManager.GetJobStatus("second-precision-job").History!.Count == 2);

            // Assert
            status = jobManager.GetJobStatus("second-precision-job");
            Assert.Equal(new DateTime(2024, 1, 1, 0, 1, 10, DateTimeKind.Utc), status.History![0].Scheduled);
        }
        finally
        {
            await host.StopAsync(TestCancellationToken);
        }
    }

    private IHost BuildHost(TimeProvider timeProvider, CountingJob job, string cronSchedule, string jobName) =>
        BuildHost(timeProvider, new InMemoryCacheClient(o => o.LoggerFactory(Log)), new InMemoryMessageBus(), _ => job, cronSchedule, jobName);

    private IHost BuildHost(TimeProvider timeProvider, ICacheClient cache, IMessageBus messageBus, Func<IServiceProvider, IJob> jobFactory, string cronSchedule, string jobName, bool distributed = false, bool runJobs = true)
    {
        return new HostBuilder()
            .ConfigureServices(services =>
            {
                services.AddSingleton<ILoggerFactory>(Log);
                services.AddSingleton<TimeProvider>(timeProvider);
                services.AddSingleton<ICacheClient>(cache);
                services.AddSingleton<IMessageBus>(messageBus);
                services.AddJobScheduler(o => o.RunJobs = runJobs);
                if (distributed)
                    services.AddDistributedCronJob<CountingJob>(cronSchedule, o => o.Name(jobName).CronTimeZone("UTC").JobFactory(jobFactory));
                else
                    services.AddCronJob<CountingJob>(cronSchedule, o => o.Name(jobName).CronTimeZone("UTC").JobFactory(jobFactory));
            })
            .Build();
    }

    private async Task AdvanceAsync(FakeTimeProvider timeProvider, TimeSpan step, int steps)
    {
        for (int i = 0; i < steps; i++)
        {
            timeProvider.Advance(step);
            await Task.Delay(10, TestCancellationToken);
        }

        await Task.Delay(50, TestCancellationToken);
    }

    private async Task AdvanceUntilAsync(FakeTimeProvider timeProvider, TimeSpan step, Func<bool> condition, int maxSteps = 200)
    {
        for (int i = 0; i < maxSteps && !condition(); i++)
        {
            timeProvider.Advance(step);
            await Task.Delay(10, TestCancellationToken);
        }

        Assert.True(condition());
    }

    private sealed class BlockingJob : IJob
    {
        private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _runCount;

        public int RunCount => Volatile.Read(ref _runCount);

        public void Release() => _gate.TrySetResult();

        public async Task<JobResult> RunAsync(CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _runCount) == 1)
                await _gate.Task.WaitAsync(cancellationToken);

            return JobResult.Success;
        }
    }
}
