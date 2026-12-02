using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Foundatio.Caching;
using Foundatio.Extensions.Hosting.Jobs;
using Foundatio.Jobs;
using Foundatio.Messaging;
using Foundatio.Xunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Foundatio.Tests.Hosting;

public class ScheduledJobTests : TestWithLoggingBase
{
    private readonly ITestOutputHelper _output;

    public ScheduledJobTests(ITestOutputHelper output) : base(output)
    {
        _output = output;
    }

    [Fact]
    public async Task CanRunCronJobWithSecondPrecisionSchedule()
    {
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var cache = new InMemoryCacheClient(o => o.LoggerFactory(Log));
        await using var serviceProvider = BuildServiceProvider(timeProvider, cache, "10 * * * * *", "second-precision-job");
        var jobManager = serviceProvider.GetRequiredService<JobManager>();
        var service = new ScheduledJobService(serviceProvider, jobManager);
        await service.StartAsync(TestCancellationToken);
        await WaitForSchedulerAsync(jobManager, "second-precision-job");

        try
        {
            // not due until second 10 of the minute
            Assert.Empty(jobManager.GetJobStatus("second-precision-job").History!);

            timeProvider.Advance(TimeSpan.FromSeconds(10));
            await WaitUntilAsync(() => jobManager.GetJobStatus("second-precision-job").History!.Count == 1);

            var status = jobManager.GetJobStatus("second-precision-job");
            Assert.Equal(new DateTime(2024, 1, 1, 0, 0, 10, DateTimeKind.Utc), status.History![0].Scheduled);
            Assert.Equal(new DateTime(2024, 1, 1, 0, 0, 10, DateTimeKind.Utc), status.History![0].Date);

            // runs again on the next minute, at the same second
            timeProvider.Advance(TimeSpan.FromSeconds(60));
            await WaitUntilAsync(() => jobManager.GetJobStatus("second-precision-job").History!.Count == 2);

            status = jobManager.GetJobStatus("second-precision-job");
            Assert.Equal(new DateTime(2024, 1, 1, 0, 1, 10, DateTimeKind.Utc), status.History![0].Scheduled);
        }
        finally
        {
            await service.StopAsync(TestCancellationToken);
        }
    }

    [Fact]
    public async Task CanRunCronJobWithFiveFieldSchedule()
    {
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2024, 1, 1, 0, 0, 30, TimeSpan.Zero));
        var cache = new InMemoryCacheClient(o => o.LoggerFactory(Log));
        await using var serviceProvider = BuildServiceProvider(timeProvider, cache, "*/5 * * * *", "five-field-job");
        var jobManager = serviceProvider.GetRequiredService<JobManager>();
        var service = new ScheduledJobService(serviceProvider, jobManager);
        await service.StartAsync(TestCancellationToken);
        await WaitForSchedulerAsync(jobManager, "five-field-job");

        try
        {
            // a 5-field schedule must not run until its 5 minute mark
            timeProvider.Advance(TimeSpan.FromMinutes(4));
            await Task.Delay(100, TestCancellationToken); // let the scheduler wake and re-arm its delay
            Assert.Empty(jobManager.GetJobStatus("five-field-job").History!);

            timeProvider.Advance(TimeSpan.FromMinutes(1));
            await WaitUntilAsync(() => jobManager.GetJobStatus("five-field-job").History!.Count == 1);

            var status = jobManager.GetJobStatus("five-field-job");
            Assert.Equal(new DateTime(2024, 1, 1, 0, 5, 0, DateTimeKind.Utc), status.History![0].Scheduled);
        }
        finally
        {
            await service.StopAsync(TestCancellationToken);
        }
    }

    [Fact]
    public async Task CanRunDistributedCronJobMoreThanOncePerMinute()
    {
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2024, 1, 1, 0, 0, 5, TimeSpan.Zero));
        var cache = new InMemoryCacheClient(o => o.LoggerFactory(Log));
        await using var serviceProvider = BuildServiceProvider(timeProvider, cache, "*/10 * * * * *", "sub-minute-job", distributed: true);
        var jobManager = serviceProvider.GetRequiredService<JobManager>();
        var service = new ScheduledJobService(serviceProvider, jobManager);
        await service.StartAsync(TestCancellationToken);
        await WaitForSchedulerAsync(jobManager, "sub-minute-job");

        try
        {
            timeProvider.Advance(TimeSpan.FromSeconds(5));
            await WaitUntilAsync(() => jobManager.GetJobStatus("sub-minute-job").History!.Count == 1);

            // wait until the run's job lock is released so the next occurrence can acquire it
            var lockCache = new ScopedCacheClient(cache, "lock");
            await WaitUntilAsync(() => !lockCache.ExistsAsync("sub-minute-job").GetAwaiter().GetResult());

            timeProvider.Advance(TimeSpan.FromSeconds(10));
            await WaitUntilAsync(() => jobManager.GetJobStatus("sub-minute-job").History!.Count == 2);

            var status = jobManager.GetJobStatus("sub-minute-job");
            Assert.Equal(2, status.History!.Count);
            Assert.Equal(new DateTime(2024, 1, 1, 0, 0, 20, DateTimeKind.Utc), status.History![0].Scheduled);
            Assert.Equal(new DateTime(2024, 1, 1, 0, 0, 10, DateTimeKind.Utc), status.History![1].Scheduled);
        }
        finally
        {
            await service.StopAsync(TestCancellationToken);
        }
    }

    private ServiceProvider BuildServiceProvider(TimeProvider timeProvider, ICacheClient cache, string cronSchedule, string jobName, bool distributed = false)
    {
        var services = new ServiceCollection();
        services.AddLogging(b => b.AddTestLogger(_output));
        services.AddSingleton<TimeProvider>(timeProvider);
        services.AddSingleton<ICacheClient>(cache);
        services.AddSingleton<IMessageBus>(new InMemoryMessageBus());

        if (distributed)
            services.AddDistributedCronJob<TestJob>(cronSchedule, o => o.Name(jobName).CronTimeZone("UTC"));
        else
            services.AddCronJob<TestJob>(cronSchedule, o => o.Name(jobName).CronTimeZone("UTC"));

        return services.BuildServiceProvider();
    }

    private static Task WaitForSchedulerAsync(JobManager jobManager, string jobName)
    {
        // wait until the scheduler loop has picked up the schedule and is waiting on its delay,
        // so advancing fake time deterministically wakes it
        DateTime? lastNextRun = null;
        return WaitUntilAsync(() =>
        {
            var nextRun = jobManager.GetJobStatus(jobName).NextRun;
            bool stable = nextRun.HasValue && nextRun == lastNextRun;
            lastNextRun = nextRun;
            return stable;
        });
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 5000)
    {
        var sw = Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.ElapsedMilliseconds >= timeoutMs)
                throw new TimeoutException("Timed out waiting for condition.");

            await Task.Delay(10);
        }
    }

    private class TestJob : JobBase
    {
        public TestJob(TimeProvider timeProvider, ILoggerFactory loggerFactory) : base(timeProvider, null, loggerFactory)
        {
        }

        protected override Task<JobResult> RunInternalAsync(JobContext context)
        {
            return Task.FromResult(JobResult.Success);
        }
    }
}
