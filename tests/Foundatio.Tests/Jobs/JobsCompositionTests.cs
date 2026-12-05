using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Foundatio.Jobs;
using Foundatio.Jobs.Store;
using Foundatio.Testing;
using Foundatio.Xunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace Foundatio.Tests.Jobs;

/// <summary>Which registered jobs and CRON schedules a process runs, and what it can read of the rest.</summary>
public class JobsCompositionTests : TestWithLoggingBase
{
    private static readonly DateTimeOffset NewYear = new(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private readonly InMemoryJobStore _store = new();
    private readonly Probe _probe = new();
    private readonly List<ServiceProvider> _providers = [];
    private readonly List<IHostedService> _hosted = [];
    private readonly ITestOutputHelper _output;

    public JobsCompositionTests(ITestOutputHelper output) : base(output)
    {
        _output = output;
    }

    [Fact]
    public async Task RunJobsWhere_DecidedFromOptionsAtStart_RunsOnlyTheJobsAndSchedulesItAllows()
    {
        // Arrange
        var seen = new ConcurrentQueue<JobRegistrationInfo>();
        var provider = await StartAsync(j => j
            .AddCronJob<CompositionTickJob>("0 0 1 1 *")
            .AddJob<CompositionReportJob>()
            .AddCronJob<LegacyJob<CompositionLegacyJob>>("0 0 1 1 *")
            .AddCronJob("0 0 1 1 *", new CompositionReport("nightly"), new CronJobOptions { Name = "composition.nightly-report" })
            .RunJobsWhere((services, job) =>
            {
                seen.Enqueue(job);
                return job.JobType is { } type && services.GetRequiredService<IOptions<WorkerSettings>>().Value.Runs.Contains(type.Name);
            }),
            // Read when the host starts, so configuration added after registration counts.
            s => s.Configure<WorkerSettings>(o => o.Runs = [nameof(CompositionReportJob)]));
        var jobs = provider.GetRequiredService<IJobClient>();
        var status = provider.GetRequiredService<JobsStatus>();

        // Act
        var report = await jobs.EnqueueAsync(new CompositionReport("adhoc"), cancellationToken: TestCancellationToken);
        var tick = await jobs.EnqueueAsync<CompositionTickJob>(cancellationToken: TestCancellationToken);
        await new JobScheduler(provider.GetRequiredService<JobsRuntime>(), provider.GetRequiredService<JobClient>()).RunDueAsync(NewYear, TestCancellationToken);

        // Assert
        Assert.Equal(JobState.Succeeded, (await report.WaitForCompletionAsync(TimeSpan.FromSeconds(10), TestCancellationToken)).State);
        await WaitForAsync(() => _probe.Reports.Count == 2);
        Assert.Equal(["adhoc", "nightly"], _probe.Reports.Order());
        Assert.Equal(JobState.Queued, (await tick.GetAsync(TestCancellationToken))!.State);
        Assert.Equal(0, _probe.Ticks);
        Assert.Equal(["cron:composition.nightly-report:20200101T000000Z"], (await _store.QueryAsync(new JobQuery { Limit = 100 }, TestCancellationToken)).Jobs
            .Where(j => j.ScheduleName is not null).Select(j => j.Id));

        Assert.Equal(["worker", "scheduler"], status.GetComponents().Select(c => c.Name));
        var schedules = status.GetSchedules();
        Assert.Equal(["composition.legacy", "composition.nightly-report", "composition.tick"], schedules.Select(s => s.Name));
        Assert.Equal([false, true, false], schedules.Select(s => s.RunsHere));
        Assert.All(schedules, s => Assert.Equal("0 0 1 1 *", s.CronExpression));
        Assert.All(schedules, s => Assert.Equal(TimeZoneInfo.Utc, s.TimeZone));
        Assert.All(schedules, s => Assert.Equal(TimeZoneInfo.Utc.Id, s.TimeZoneId));
        var json = System.Text.Json.JsonSerializer.SerializeToElement(schedules[1]);
        Assert.Equal(TimeZoneInfo.Utc.Id, json.GetProperty(nameof(CronScheduleInfo.TimeZoneId)).GetString());
        Assert.False(json.TryGetProperty(nameof(CronScheduleInfo.TimeZone), out _));
        Assert.Equal(new DateTimeOffset(DateTimeOffset.UtcNow.Year + 1, 1, 1, 0, 0, 0, TimeSpan.Zero), schedules[0].NextDue);
        Assert.Equal("composition.report", schedules[1].JobName);

        var job = seen.Where(i => i.ScheduleName is null).OrderBy(i => i.JobName).ToList();
        Assert.Equal(["composition.legacy", "composition.report", "composition.tick"], job.Select(i => i.JobName));
        Assert.Equal([typeof(CompositionLegacyJob), typeof(CompositionReportJob), typeof(CompositionTickJob)], job.Select(i => i.JobType));
        Assert.Equal([null, typeof(CompositionReport), null], job.Select(i => i.ArgumentsType));
        var scheduled = seen.Where(i => i.ScheduleName is not null).OrderBy(i => i.ScheduleName).ToList();
        Assert.Equal([typeof(CompositionLegacyJob), typeof(CompositionReportJob), typeof(CompositionTickJob)], scheduled.Select(i => i.JobType));
        Assert.Equal([null, typeof(CompositionReport), null], scheduled.Select(i => i.ArgumentsType));

        var started = Assert.Single(Log.LogEntries, e => e.Message.Contains("RunJobsWhere", StringComparison.Ordinal));
        Assert.Equal(LogLevel.Information, started.LogLevel);
        Assert.Contains("1 of 3 registered jobs and 1 of 3 CRON schedules", started.Message);
        Assert.Contains("jobs composition.legacy, composition.tick and schedules composition.legacy, composition.tick", started.Message);
        Assert.DoesNotContain(Log.LogEntries, e => e.Message.Contains("which no job registered in this process runs", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RunJobsWhere_LeavingEverythingOut_WarnsRunsNothingAndStillReportsOnTheSchedules()
    {
        // Arrange
        bool optionsCreated = false;
        var provider = await StartAsync(j => j
            .AddCronJob<CompositionTickJob>("0 0 1 1 *")
            .AddJob<CompositionReportJob>(_ =>
            {
                optionsCreated = true;
                return new JobTypeOptions();
            })
            .RunJobsWhere((_, _) => false));
        var status = provider.GetRequiredService<JobsStatus>();

        // Act
        var report = await provider.GetRequiredService<IJobClient>().EnqueueAsync(new CompositionReport("waits"), cancellationToken: TestCancellationToken);
        await Task.Delay(200, TestCancellationToken);
        var health = await status.GetScheduleHealthAsync("composition.tick", TimeSpan.FromDays(400), TestCancellationToken);

        // Assert
        Assert.Equal(JobState.Queued, (await report.GetAsync(TestCancellationToken))!.State);
        Assert.False(optionsCreated);
        Assert.Empty(status.GetComponents());
        var schedule = Assert.Single(status.GetSchedules());
        Assert.False(schedule.RunsHere);
        Assert.NotNull(schedule.NextDue);
        Assert.True(health.IsNew);
        Assert.Null(health.LatestOccurrence);
        Assert.Equal(schedule.NextDue, health.NextDue);
        status.ValidateHealthCheck("composition.tick", TimeSpan.FromDays(400));
        var warning = Assert.Single(Log.LogEntries, e => e.Message.Contains("RunJobsWhere", StringComparison.Ordinal));
        Assert.Equal(LogLevel.Information, warning.LogLevel);
        Assert.Contains("left none of the 2 registered jobs and 1 CRON schedules", warning.Message);
        Assert.DoesNotContain(Log.LogEntries, e => e.Message.StartsWith("Scheduling", StringComparison.Ordinal));
    }

    [Fact]
    public async Task EnqueueAsync_OnAProcessLocalStoreForAJobThisProcessDoesNotRun_Throws()
    {
        // Arrange
        var unregistered = await StartAsync(j => j.UseInMemory().AddJob<CompositionTickJob>());
        var leftOut = await StartAsync(j => j.UseInMemory().AddJob<CompositionTickJob>().AddJob<CompositionReportJob>()
            .RunJobsWhere((_, job) => job.JobType != typeof(CompositionReportJob)));
        var shared = await StartAsync(j => j.AddJob<CompositionTickJob>());

        // Act
        var never = await Assert.ThrowsAsync<InvalidOperationException>(() => unregistered.GetRequiredService<IJobClient>().EnqueueAsync(new CompositionReport("never"), cancellationToken: TestCancellationToken));
        var notHere = await Assert.ThrowsAsync<InvalidOperationException>(() => leftOut.GetRequiredService<IJobClient>().EnqueueAsync(new CompositionReport("left out"), cancellationToken: TestCancellationToken));
        var waits = await shared.GetRequiredService<IJobClient>().EnqueueAsync(new CompositionReport("elsewhere"), cancellationToken: TestCancellationToken);
        var ticks = await unregistered.GetRequiredService<IJobClient>().EnqueueAsync<CompositionTickJob>(cancellationToken: TestCancellationToken);

        // Assert
        Assert.Contains("composition.report would never run", never.Message);
        Assert.Contains("UseRedis()", never.Message);
        Assert.Contains("RunJobsWhere leaves it out", notHere.Message);
        Assert.Equal(JobState.Queued, (await waits.GetAsync(TestCancellationToken))!.State);
        Assert.NotNull(await ticks.GetAsync(TestCancellationToken));
    }

    [Fact]
    public async Task GetScheduleHealthAsync_ReadFromAProcessThatDoesNotRunTheSchedule_ReportsTheLatestOccurrenceInAnyState()
    {
        // Arrange
        var runner = await StartAsync(j => j.AddCronJob<CompositionTickJob>("0 0 1 1 *"));
        var reader = await StartAsync(j => j.AddCronJob<CompositionTickJob>("0 0 1 1 *").RunJobsWhere((_, _) => false));
        var newYear = new DateTimeOffset(DateTimeOffset.UtcNow.Year, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var window = DateTimeOffset.UtcNow - newYear + TimeSpan.FromDays(400);
        await new JobScheduler(runner.GetRequiredService<JobsRuntime>(), runner.GetRequiredService<JobClient>()).RunDueAsync(newYear.AddYears(-1), TestCancellationToken);
        await WaitForAsync(() => _probe.Ticks == 1);
        string succeeded = $"cron:composition.tick:{newYear.AddYears(-1).UtcDateTime:yyyyMMdd'T'HHmmss'Z'}";
        await WaitForAsync(() => _store.GetAsync(succeeded, TestCancellationToken).Result?.State == JobState.Succeeded);
        var queued = await _store.CreateAsync(new JobInfo
        {
            Id = $"cron:composition.tick:{newYear.UtcDateTime:yyyyMMdd'T'HHmmss'Z'}",
            Name = "composition.tick",
            ScheduleName = "composition.tick",
            CreatedAt = DateTimeOffset.UtcNow,
            AvailableAt = DateTimeOffset.UtcNow.AddDays(1),
            ScheduledFor = newYear
        }, TestCancellationToken);

        // Act
        var health = await reader.GetRequiredService<JobsStatus>().GetScheduleHealthAsync("composition.tick", window, TestCancellationToken);

        // Assert
        Assert.Equal(succeeded, health.LastSucceeded?.Id);
        Assert.Equal(queued, health.LatestOccurrence?.Id);
        Assert.Equal(JobState.Queued, health.LatestOccurrence?.State);
        Assert.False(health.IsOverdue);
        Assert.False(Assert.Single(reader.GetRequiredService<JobsStatus>().GetSchedules()).RunsHere);
        Assert.True(Assert.Single(runner.GetRequiredService<JobsStatus>().GetSchedules()).RunsHere);
    }

    [Fact]
    public async Task RunJobsWhere_UnderTheTestHarness_SaysWhyALeftOutJobDoesNotRun()
    {
        // Arrange
        var builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders().AddTestLogger(_output);
        builder.Services.AddSingleton(_probe);
        builder.Services.AddFoundatioJobs(j => j.UseInMemory()
            .AddJob<CompositionReportJob>()
            .AddJob<CompositionTickJob>()
            .RunJobsWhere((_, job) => job.JobType != typeof(CompositionReportJob)));
        builder.Services.AddFoundatioTestHarness();
        using var host = builder.Build();
        await host.StartAsync(TestCancellationToken);
        var harness = host.Services.GetRequiredService<FoundatioTestHarness>();
        var jobs = host.Services.GetRequiredService<IJobClient>();

        // Act
        await jobs.EnqueueAsync<CompositionTickJob>(cancellationToken: TestCancellationToken);
        await jobs.EnqueueAsync(new CompositionReport("left-out"), cancellationToken: TestCancellationToken);
        await harness.WaitForJobAsync<CompositionTickJob>(cancellationToken: TestCancellationToken);
        var timeout = await Assert.ThrowsAsync<TimeoutException>(() => harness.WaitForJobAsync<CompositionReport>(timeout: TimeSpan.FromMilliseconds(200), cancellationToken: TestCancellationToken));
        var scoped = await Assert.ThrowsAsync<InvalidOperationException>(() => harness.ProcessPendingAsync<CompositionReport>(cancellationToken: TestCancellationToken));

        // Assert
        Assert.Contains("RunJobsWhere leaves it out", timeout.Message);
        Assert.Contains("RunJobsWhere leaves it out", scoped.Message);
        Assert.Empty(_probe.Reports);
        await host.StopAsync(TestCancellationToken);
    }

    [Fact]
    public void RunJobsWhere_WithoutAPredicate_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => new ServiceCollection().AddFoundatioJobs(j => j.RunJobsWhere(null!)));
    }

    public override async ValueTask DisposeAsync()
    {
        await StopAsync();
        await base.DisposeAsync();
    }

    private async Task<ServiceProvider> StartAsync(Action<FoundatioJobsBuilder> configure, Action<IServiceCollection>? services = null)
    {
        var collection = new ServiceCollection();
        collection.AddSingleton<ILoggerFactory>(Log);
        collection.AddSingleton(typeof(ILogger<>), typeof(Logger<>));
        collection.AddSingleton(_probe);
        services?.Invoke(collection);
        collection.AddFoundatioJobs(j =>
        {
            j.UseStore(_store).Configure(o => o.ShutdownTimeout = TimeSpan.Zero);
            configure(j);
        });

        var provider = collection.BuildServiceProvider();
        _providers.Add(provider);
        foreach (var service in provider.GetServices<IHostedService>())
        {
            await service.StartAsync(TestCancellationToken);
            _hosted.Add(service);
        }

        return provider;
    }

    private async Task StopAsync()
    {
        foreach (var service in Enumerable.Reverse(_hosted))
            await service.StopAsync(CancellationToken.None);
        _hosted.Clear();

        foreach (var provider in _providers)
            await provider.DisposeAsync();
        _providers.Clear();
    }

    private async Task WaitForAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("The condition was not met in time.");

            await Task.Delay(10, TestCancellationToken);
        }
    }

    public sealed class WorkerSettings
    {
        public string[] Runs { get; set; } = [];
    }

    public sealed class Probe
    {
        private int _ticks;

        public ConcurrentQueue<string> Reports { get; } = new();
        public int Ticks => Volatile.Read(ref _ticks);

        public void Tick() => Interlocked.Increment(ref _ticks);
    }

    [Job(Name = "composition.tick")]
    public sealed class CompositionTickJob(Probe probe) : IJobHandler
    {
        public Task HandleAsync(IJobContext context, CancellationToken cancellationToken)
        {
            probe.Tick();
            return Task.CompletedTask;
        }
    }

    [Job(Name = "composition.report")]
    public sealed record CompositionReport(string Name);

    public sealed class CompositionReportJob(Probe probe) : IJobHandler<CompositionReport>
    {
        public Task HandleAsync(CompositionReport arguments, IJobContext context, CancellationToken cancellationToken)
        {
            probe.Reports.Enqueue(arguments.Name);
            return Task.CompletedTask;
        }
    }

    [Job(Name = "composition.legacy")]
    public sealed class CompositionLegacyJob : IJob
    {
        public Task<JobResult> RunAsync(CancellationToken cancellationToken = default) => Task.FromResult(JobResult.Success);
    }
}
