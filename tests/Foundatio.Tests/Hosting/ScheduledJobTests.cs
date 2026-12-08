using System;
using System.Threading;
using System.Threading.Tasks;
using Foundatio.Caching;
using Foundatio.Extensions.Hosting.Jobs;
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
    public async Task StartAsync_DistributedSubMinuteJob_TwoInstancesRunEachOccurrenceOnce()
    {
        // Arrange
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2024, 1, 1, 0, 0, 5, TimeSpan.Zero));
        var cache = new InMemoryCacheClient(o => o.LoggerFactory(Log));
        var messageBus = new InMemoryMessageBus();
        var job = new CountingJob();
        using var host1 = BuildHost(timeProvider, cache, messageBus, job, "*/10 * * * * *", "sub-minute-job", distributed: true);
        using var host2 = BuildHost(timeProvider, cache, messageBus, job, "*/10 * * * * *", "sub-minute-job", distributed: true);

        // Act
        await host1.StartAsync(TestCancellationToken);
        await host2.StartAsync(TestCancellationToken);
        await AdvanceUntilAsync(timeProvider, TimeSpan.FromSeconds(1), () => job.RunCount >= 3);

        // Assert — the :10, :20 and :30 occurrences each run exactly once across both instances
        Assert.Equal(3, job.RunCount);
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
        await AdvanceUntilAsync(timeProvider, TimeSpan.FromSeconds(1), () => jobManager.GetJobStatus("five-field-job").History!.Count == 1, maxSteps: 400);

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
        await AdvanceUntilAsync(timeProvider, TimeSpan.FromSeconds(1), () => jobManager.GetJobStatus("second-precision-job").History!.Count == 1);

        // Assert
        var status = jobManager.GetJobStatus("second-precision-job");
        Assert.Equal(new DateTime(2024, 1, 1, 0, 0, 10, DateTimeKind.Utc), status.History![0].Scheduled);
        Assert.Equal(new DateTime(2024, 1, 1, 0, 0, 10, DateTimeKind.Utc), status.History![0].Date);

        // Act — runs again on the next minute at the same second
        await AdvanceUntilAsync(timeProvider, TimeSpan.FromSeconds(1), () => jobManager.GetJobStatus("second-precision-job").History!.Count == 2);

        // Assert
        status = jobManager.GetJobStatus("second-precision-job");
        Assert.Equal(new DateTime(2024, 1, 1, 0, 1, 10, DateTimeKind.Utc), status.History![0].Scheduled);
    }

    private IHost BuildHost(TimeProvider timeProvider, CountingJob job, string cronSchedule, string jobName) =>
        BuildHost(timeProvider, new InMemoryCacheClient(o => o.LoggerFactory(Log)), new InMemoryMessageBus(), job, cronSchedule, jobName);

    private IHost BuildHost(TimeProvider timeProvider, ICacheClient cache, IMessageBus messageBus, CountingJob job, string cronSchedule, string jobName, bool distributed = false)
    {
        return new HostBuilder()
            .ConfigureServices(services =>
            {
                services.AddSingleton<ILoggerFactory>(Log);
                services.AddSingleton<TimeProvider>(timeProvider);
                services.AddSingleton<ICacheClient>(cache);
                services.AddSingleton<IMessageBus>(messageBus);
                if (distributed)
                    services.AddDistributedCronJob<CountingJob>(cronSchedule, o => o.Name(jobName).CronTimeZone("UTC").JobFactory(_ => job));
                else
                    services.AddCronJob<CountingJob>(cronSchedule, o => o.Name(jobName).CronTimeZone("UTC").JobFactory(_ => job));
            })
            .Build();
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
}
