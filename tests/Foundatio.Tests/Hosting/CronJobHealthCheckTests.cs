using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Foundatio.Jobs;
using Foundatio.Jobs.Store;
using Foundatio.Xunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Foundatio.Tests.Hosting;

public class CronJobHealthCheckTests : TestWithLoggingBase
{
    private const string Schedule = "tests.count-events";
    private const string Check = "count-events";

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero));
    private readonly InMemoryJobStore _store;
    private readonly List<ServiceProvider> _providers = [];
    private readonly List<IHostedService> _hostedServices = [];

    public CronJobHealthCheckTests(ITestOutputHelper output) : base(output)
    {
        _store = new InMemoryJobStore(_time);
    }

    [Fact]
    public async Task AddFoundatioCronJob_WhenAnotherInstanceRanTheLatestOccurrence_ReportsHealthy()
    {
        var runner = await StartAsync(runsSchedule: true);
        var other = await StartAsync(runsSchedule: false);
        await WaitForSucceededAsync(1);

        var entry = await CheckAsync(other);

        Assert.Equal(HealthStatus.Healthy, entry.Status);
        Assert.Contains("2026-01-01T12:00:00", entry.Description);
        Assert.Equal(await CheckAsync(runner), entry, (a, b) => a.Status == b.Status && a.Description == b.Description);
    }

    [Fact]
    public async Task AddFoundatioCronJob_InAStartedProcessThatRunJobsWhereLeavesTheScheduleOut_ReportsWhatTheRunnerRan()
    {
        var runner = await StartAsync(runsSchedule: true);
        var web = await StartAsync(runsSchedule: true, runJobsWhere: (_, _) => false);
        await WaitForSucceededAsync(1);

        var entry = await CheckAsync(web);

        Assert.Equal(HealthStatus.Healthy, entry.Status);
        Assert.Equal(await CheckAsync(runner), entry, (a, b) => a.Status == b.Status && a.Description == b.Description);
        Assert.Empty(web.GetRequiredService<JobsStatus>().GetComponents());
        Assert.False(Assert.Single(web.GetRequiredService<JobsStatus>().GetSchedules()).RunsHere);
    }

    [Fact]
    public async Task AddFoundatioCronJob_WithZeroRetention_ReportsHealthyUntilTheWindowPassesWithoutASuccessThenDegraded()
    {
        var runner = await StartAsync(runsSchedule: true);
        await WaitForSucceededAsync(1);
        for (int occurrence = 2; occurrence <= 4; occurrence++)
        {
            _time.Advance(TimeSpan.FromSeconds(5));
            await WaitForSucceededAsync(occurrence);
            Assert.Equal(HealthStatus.Healthy, (await CheckAsync(runner)).Status);
        }

        await StopAsync();
        var other = await StartAsync(runsSchedule: false);
        _time.Advance(TimeSpan.FromSeconds(10));
        Assert.Equal(HealthStatus.Healthy, (await CheckAsync(other)).Status);

        _time.Advance(TimeSpan.FromSeconds(10));
        var entry = await CheckAsync(other);

        Assert.Equal(HealthStatus.Degraded, entry.Status);
        Assert.Equal($"No occurrence of CRON schedule {Schedule} scheduled in the last 00:00:15 has succeeded; {NoOccurrenceCreated}", entry.Description);
    }

    /// <summary>
    /// RT13-1: with no retention, a success used to be kept only until the next occurrence was due plus a minute, so a
    /// run of the next one longer than that left no success in the store and the check failed on every occurrence.
    /// </summary>
    [Theory]
    [InlineData("0 */5 * * * *", 5, 15)]
    [InlineData("0 0 * * * *", 60, 65)]
    public async Task AddFoundatioCronJob_WithZeroRetention_StaysHealthyWhileTheNextOccurrenceRunsLongerThanAMinute(string cron, int gapMinutes, int windowMinutes)
    {
        var gap = TimeSpan.FromMinutes(gapMinutes);
        var runner = await StartAsync(runsSchedule: true, cron: cron, succeededWithin: TimeSpan.FromMinutes(windowMinutes));
        var occurrence = _time.GetUtcNow();
        await WaitForOccurrenceAsync(occurrence, JobState.Succeeded);
        for (int i = 0; i < 3; i++)
        {
            _time.Advance(gap);
            occurrence += gap;
            await WaitForOccurrenceAsync(occurrence, JobState.Succeeded);
        }

        CountEventsJob.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _time.Advance(gap);
        await WaitForOccurrenceAsync(occurrence + gap, JobState.Running);
        _time.Advance(TimeSpan.FromMinutes(2));

        var whileRunning = await CheckAsync(runner);
        CountEventsJob.Gate.TrySetResult();
        await WaitForOccurrenceAsync(occurrence + gap, JobState.Succeeded);

        Assert.Equal(HealthStatus.Healthy, whileRunning.Status);
        Assert.Contains($"scheduled for {occurrence:yyyy-MM-ddTHH:mm:ss}", whileRunning.Description);
        Assert.Equal(HealthStatus.Healthy, (await CheckAsync(runner)).Status);
    }

    /// <summary>
    /// Each occurrence's job is kept until the occurrence after next is due, plus a minute for clocks: longer than a
    /// scheduler could create the occurrence again, so it still runs once, and no longer than that with no retention.
    /// </summary>
    [Fact]
    public async Task CronSchedule_WithZeroRetention_KeepsEachOccurrenceUntilTheOccurrenceAfterNextIsDue()
    {
        await StartAsync(runsSchedule: true, cron: "0 0 * * * *", succeededWithin: TimeSpan.FromMinutes(65));
        var other = await StartAsync(runsSchedule: false, cron: "0 0 * * * *", succeededWithin: TimeSpan.FromMinutes(65));
        var start = _time.GetUtcNow();
        await WaitForOccurrenceAsync(start, JobState.Succeeded);
        const string first = "cron:tests.count-events:20260101T120000Z";
        Assert.Equal(new DateTimeOffset(2026, 1, 1, 14, 1, 0, TimeSpan.Zero), (await _store.GetAsync(first, TestCancellationToken))!.RetainUntil);

        _time.Advance(TimeSpan.FromHours(1));
        await WaitForOccurrenceAsync(start.AddHours(1), JobState.Succeeded);
        await new JobScheduler(other.GetRequiredService<JobsRuntime>(), other.GetRequiredService<JobClient>()).RunDueAsync(_time.GetUtcNow() - TimeSpan.FromHours(1), TestCancellationToken);
        _time.Advance(TimeSpan.FromMinutes(61));
        await WaitForOccurrenceAsync(start.AddHours(2), JobState.Succeeded);

        Assert.Null(await _store.GetAsync(first, TestCancellationToken));
        Assert.Equal(2, await _store.CountAsync(JobState.Succeeded, Schedule, TestCancellationToken));
        Assert.Equal(0, await _store.CountAsync(JobState.Queued, Schedule, TestCancellationToken));
    }

    /// <summary>RT13-2: jobs of the schedule's job name that succeed after the occurrence used to hide it once there were 1,000.</summary>
    [Fact]
    public async Task AddFoundatioCronJob_WhenAThousandAdHocJobsOfTheSameNameSucceedAfterTheOccurrence_StillSeesTheOccurrence()
    {
        var window = TimeSpan.FromHours(1);
        var runner = await StartAsync(runsSchedule: true, cron: "0 30 12 * * *", succeededWithin: window, cronOptions: new CronJobOptions());
        _time.Advance(TimeSpan.FromMinutes(30));
        await WaitForOccurrenceAsync(_time.GetUtcNow(), JobState.Succeeded);
        await StopAsync();

        _time.Advance(TimeSpan.FromSeconds(1));
        for (int i = 0; i < 1000; i++)
        {
            await _store.CreateAsync(new JobInfo { Id = $"adhoc-{i}", Name = Schedule, CreatedAt = _time.GetUtcNow(), AvailableAt = _time.GetUtcNow() }, TestCancellationToken);
            var claimed = await _store.ClaimOneAsync(new JobClaimRequest { Names = [Schedule], WorkerId = "w", LeaseDuration = TimeSpan.FromMinutes(1) }, TestCancellationToken);
            await _store.CompleteAsync(claimed!.Id, claimed.ClaimToken!, JobCompletion.Succeeded(TimeSpan.FromDays(1)), TestCancellationToken);
        }

        _time.Advance(TimeSpan.FromMinutes(35));
        var store = new CountingJobStore(_store);
        var checker = await StartAsync(runsSchedule: false, cron: "0 30 12 * * *", succeededWithin: window, cronOptions: new CronJobOptions(), store: store);
        var entry = await CheckAsync(checker);

        Assert.Equal(HealthStatus.Healthy, entry.Status);
        Assert.Contains("scheduled for 2026-01-01T12:30:00", entry.Description);
        Assert.Equal((1, 0), (store.Gets, store.Queries));
    }

    [Fact]
    public async Task GetScheduleHealthAsync_ReportsTheLastSuccessTheNextOccurrenceAndWhetherTheScheduleIsNewOrOverdue()
    {
        var window = TimeSpan.FromMinutes(65);
        var store = new CountingJobStore(_store);
        var runner = await StartAsync(runsSchedule: true, cron: "0 0 * * * *", succeededWithin: window, store: store);
        var status = runner.GetRequiredService<JobsStatus>();
        await WaitForOccurrenceAsync(_time.GetUtcNow(), JobState.Succeeded);
        var noon = _time.GetUtcNow();

        CountEventsJob.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _time.Advance(TimeSpan.FromHours(1));
        await WaitForOccurrenceAsync(noon.AddHours(1), JobState.Running);
        _time.Advance(TimeSpan.FromMinutes(2));
        store.Reset();
        var health = await status.GetScheduleHealthAsync(Schedule, window, TestCancellationToken);

        Assert.Equal(Schedule, health.ScheduleName);
        Assert.Equal(window, health.SucceededWithin);
        Assert.Equal("cron:tests.count-events:20260101T120000Z", health.LastSucceeded?.Id);
        Assert.Equal(noon, health.LastSucceeded!.ScheduledFor);
        Assert.Equal(noon.AddHours(2), health.NextDue);
        Assert.False(health.IsNew);
        Assert.False(health.IsOverdue);
        Assert.Equal((2, 0), (store.Gets, store.Queries));

        CountEventsJob.Gate.TrySetResult();
        await WaitForOccurrenceAsync(noon.AddHours(1), JobState.Succeeded);
        await StopAsync();
        _time.Advance(window);
        var checker = await StartAsync(runsSchedule: false, cron: "0 0 * * * *", succeededWithin: window);
        health = await checker.GetRequiredService<JobsStatus>().GetScheduleHealthAsync(Schedule, window, TestCancellationToken);

        Assert.Null(health.LastSucceeded);
        Assert.False(health.IsNew);
        Assert.True(health.IsOverdue);
    }

    /// <summary>RT13-6: the window is compared with the occurrence a job was scheduled for, not when some instance created it.</summary>
    [Fact]
    public async Task GetScheduleHealthAsync_ForAnOccurrenceCreatedLate_ComparesTheOccurrenceWithTheWindow()
    {
        var window = TimeSpan.FromMinutes(65);
        var checker = await StartAsync(runsSchedule: false, cron: "0 0 * * * *", succeededWithin: window);
        var noon = _time.GetUtcNow();
        _time.Advance(TimeSpan.FromMinutes(30));
        await _store.CreateAsync(new JobInfo { Id = "cron:tests.count-events:20260101T120000Z", Name = Schedule, ScheduleName = Schedule, CreatedAt = _time.GetUtcNow(), AvailableAt = noon, ScheduledFor = noon }, TestCancellationToken);
        var claimed = await _store.ClaimOneAsync(new JobClaimRequest { Names = [Schedule], WorkerId = "w", LeaseDuration = TimeSpan.FromMinutes(1) }, TestCancellationToken);
        await _store.CompleteAsync(claimed!.Id, claimed.ClaimToken!, JobCompletion.Succeeded(TimeSpan.FromDays(1)), TestCancellationToken);
        var status = checker.GetRequiredService<JobsStatus>();

        _time.Advance(TimeSpan.FromMinutes(34));
        Assert.Equal(noon, (await status.GetScheduleHealthAsync(Schedule, window, TestCancellationToken)).LastSucceeded?.ScheduledFor);

        _time.Advance(TimeSpan.FromMinutes(2));
        var health = await status.GetScheduleHealthAsync(Schedule, window, TestCancellationToken);
        Assert.Null(health.LastSucceeded);
        Assert.True(health.IsOverdue);
    }

    [Fact]
    public async Task AddFoundatioCronJob_WhenTheOccurrencesFail_ReportsTheFailureStatus()
    {
        var other = await StartAsync(runsSchedule: false, failureStatus: HealthStatus.Unhealthy);
        await _store.CreateAsync(new JobInfo { Id = "cron:tests.count-events:20260101T120000Z", Name = Schedule, ScheduleName = Schedule, CreatedAt = _time.GetUtcNow(), AvailableAt = _time.GetUtcNow() }, TestCancellationToken);
        var claimed = await _store.ClaimOneAsync(new JobClaimRequest { Names = [Schedule], WorkerId = "w", LeaseDuration = TimeSpan.FromMinutes(1) }, TestCancellationToken);
        await _store.CompleteAsync(claimed!.Id, claimed.ClaimToken!, JobCompletion.Failed(TimeSpan.FromDays(1), "Elasticsearch is down"), TestCancellationToken);

        var entry = await CheckAsync(other);

        Assert.Equal(HealthStatus.Unhealthy, entry.Status);
        Assert.Equal($"No occurrence of CRON schedule {Schedule} scheduled in the last 00:00:15 has succeeded; the latest, {claimed.Id}, scheduled for "
            + "2026-01-01T12:00:00.0000000+00:00, failed on attempt 1: Elasticsearch is down", entry.Description);
        Assert.Equal(claimed.Id, entry.Data["latestJobId"]);
        Assert.Equal("Failed", entry.Data["latestState"]);
        Assert.Equal(1, entry.Data["latestAttempt"]);
        Assert.Equal("Elasticsearch is down", entry.Data["latestError"]);
        Assert.Equal(new DateTimeOffset(2026, 1, 1, 12, 0, 5, TimeSpan.Zero), entry.Data["nextDue"]);
    }

    [Fact]
    public async Task AddFoundatioCronJob_WhenTheLatestOccurrenceIsStuck_SaysWhetherItIsRunningOrNeverStarted()
    {
        var other = await StartAsync(runsSchedule: false);
        var occurrence = new DateTimeOffset(2026, 1, 1, 12, 0, 5, TimeSpan.Zero);
        await _store.CreateAsync(new JobInfo { Id = "cron:tests.count-events:20260101T120005Z", Name = Schedule, ScheduleName = Schedule, CreatedAt = occurrence, AvailableAt = occurrence }, TestCancellationToken);
        _time.Advance(TimeSpan.FromSeconds(16));

        var queued = await CheckAsync(other);

        Assert.Equal(HealthStatus.Degraded, queued.Status);
        Assert.EndsWith($"the latest, cron:tests.count-events:20260101T120005Z, scheduled for 2026-01-01T12:00:05.0000000+00:00, is queued and has not started: "
            + $"check that a running process runs job {Schedule}", queued.Description);
        Assert.Equal("Queued", queued.Data["latestState"]);

        var claimed = await _store.ClaimOneAsync(new JobClaimRequest { Names = [Schedule], WorkerId = "worker-7", LeaseDuration = TimeSpan.FromMinutes(1) }, TestCancellationToken);
        await _store.ReportProgressAsync(claimed!.Id, claimed.ClaimToken!, 40, null, TestCancellationToken);
        var running = await CheckAsync(other);

        Assert.EndsWith("has been running since 2026-01-01T12:00:16.0000000+00:00 on worker-7 (attempt 1, 40% done)", running.Description);
        Assert.Equal("worker-7", running.Data["latestWorkerId"]);
    }

    [Theory]
    [InlineData("0 0 * * * *", 65 * 60)]
    [InlineData("0 0 1 * * *", 25 * 60 * 60)]
    public async Task AddFoundatioCronJob_OnAFreshStore_ReportsHealthyUntilTheScheduleIsOverdue(string cron, int windowSeconds)
    {
        var window = TimeSpan.FromSeconds(windowSeconds);
        var host = await StartAsync(runsSchedule: false, cron: cron, succeededWithin: window);

        var entry = await CheckAsync(host);
        Assert.Equal(HealthStatus.Healthy, entry.Status);
        Assert.Equal($"CRON schedule {Schedule} is new: no occurrence has had {FormatWindow(window)} to succeed yet", entry.Description);

        _time.Advance(window - TimeSpan.FromSeconds(1));
        Assert.Equal(HealthStatus.Healthy, (await CheckAsync(host)).Status);

        _time.Advance(TimeSpan.FromSeconds(1));
        entry = await CheckAsync(host);
        Assert.Equal(HealthStatus.Degraded, entry.Status);
        Assert.Equal($"No occurrence of CRON schedule {Schedule} scheduled in the last {FormatWindow(window)} has succeeded; {NoOccurrenceCreated}", entry.Description);
    }

    [Fact]
    public async Task AddFoundatioCronJob_OnAFreshStore_ReportsTheFirstSuccessThenFailsOnceOccurrencesStop()
    {
        _time.Advance(TimeSpan.FromMinutes(30));
        var options = new CronJobOptions { MisfireThreshold = TimeSpan.FromMinutes(1) };
        var runner = await StartAsync(runsSchedule: true, cron: "0 0 * * * *", succeededWithin: TimeSpan.FromMinutes(65), cronOptions: options);
        Assert.Equal(HealthStatus.Healthy, (await CheckAsync(runner)).Status);

        _time.Advance(TimeSpan.FromMinutes(30));
        await WaitForSucceededAsync(1);
        var entry = await CheckAsync(runner);
        Assert.Equal(HealthStatus.Healthy, entry.Status);
        Assert.Contains("last succeeded with the occurrence scheduled for 2026-01-01T13:00:00", entry.Description);

        await StopAsync();
        var other = await StartAsync(runsSchedule: false, cron: "0 0 * * * *", succeededWithin: TimeSpan.FromMinutes(65), cronOptions: options);
        _time.Advance(TimeSpan.FromMinutes(65));
        Assert.Equal(HealthStatus.Healthy, (await CheckAsync(other)).Status);

        _time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(HealthStatus.Degraded, (await CheckAsync(other)).Status);
    }

    [Fact]
    public async Task AddFoundatioCronJob_OnAnInstanceStartedAfterAnOccurrenceBecameOverdue_ReportsTheFailureLikeTheOthers()
    {
        var window = TimeSpan.FromMinutes(65);
        var earlier = await StartAsync(runsSchedule: false, cron: "0 0 * * * *", succeededWithin: window);
        Assert.Equal(HealthStatus.Healthy, (await CheckAsync(earlier)).Status);
        await _store.CreateAsync(new JobInfo { Id = "cron:tests.count-events:20260101T120000Z", Name = Schedule, ScheduleName = Schedule, CreatedAt = _time.GetUtcNow(), AvailableAt = _time.GetUtcNow() }, TestCancellationToken);

        _time.Advance(window + TimeSpan.FromSeconds(1));
        var later = await StartAsync(runsSchedule: false, cron: "0 0 * * * *", succeededWithin: window);

        Assert.Equal(HealthStatus.Degraded, (await CheckAsync(earlier)).Status);
        Assert.Equal(HealthStatus.Degraded, (await CheckAsync(later)).Status);
    }

    [Fact]
    public async Task AddFoundatioCronJob_ForAScheduleThisProcessDoesNotRegister_ReportsDegradedNamingTheSchedules()
    {
        var host = await StartAsync(runsSchedule: false, scheduleName: "tests.nope");

        var entry = await CheckAsync(host);

        Assert.Equal(HealthStatus.Degraded, entry.Status);
        Assert.Contains("tests.nope", entry.Description);
        Assert.Contains(Schedule, entry.Description);
    }

    [Fact]
    public async Task AddFoundatioCronJob_OfAJobType_ChecksTheScheduleItsAddCronJobRegistered()
    {
        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(Log);
        services.AddSingleton(typeof(ILogger<>), typeof(Logger<>));
        services.AddFoundatioJobs(j => j
            .UseStore(_store)
            .Configure(o => { o.TimeProvider = _time; o.ShutdownTimeout = TimeSpan.Zero; })
            .AddCronJob<CountEventsJob>("*/5 * * * * *")
            .AddCronJob<LegacyJob<LegacyCountJob>>("*/5 * * * * *"));
        services.AddHealthChecks()
            .AddFoundatioCronJob<CountEventsJob>(TimeSpan.FromSeconds(15))
            .AddFoundatioCronJob<LegacyCountJob>(TimeSpan.FromSeconds(15))
            .AddFoundatioCronJob<LegacyJob<LegacyCountJob>>(TimeSpan.FromSeconds(15), name: "legacy-wrapped")
            .AddFoundatioCronJob<UnscheduledJob>(TimeSpan.FromSeconds(15));
        var provider = services.BuildServiceProvider();
        _providers.Add(provider);
        foreach (var service in provider.GetServices<IHostedService>())
        {
            await service.StartAsync(TestCancellationToken);
            _hostedServices.Add(service);
        }

        string legacyName = typeof(LegacyCountJob).FullName!.Replace('+', '.');
        Assert.Equal(legacyName, JobNames.Of<LegacyCountJob>());
        Assert.Equal(legacyName, JobNames.Of<LegacyJob<LegacyCountJob>>());
        Assert.Equal(Schedule, JobNames.Of<CountEventsJob>());
        await WaitForSucceededAsync(1);
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (await _store.CountAsync(JobState.Succeeded, legacyName, TestCancellationToken) < 1)
        {
            Assert.True(DateTime.UtcNow < deadline, "The legacy job did not succeed in time.");
            await Task.Delay(10, TestCancellationToken);
        }

        var report = await provider.GetRequiredService<HealthCheckService>().CheckHealthAsync(TestCancellationToken);

        Assert.Equal(HealthStatus.Healthy, report.Entries[$"foundatio-cron-{Schedule}"].Status);
        Assert.Equal(HealthStatus.Healthy, report.Entries[$"foundatio-cron-{legacyName}"].Status);
        Assert.Equal(HealthStatus.Healthy, report.Entries["legacy-wrapped"].Status);
        var unscheduled = report.Entries[$"foundatio-cron-{JobNames.Of<UnscheduledJob>()}"];
        Assert.Equal(HealthStatus.Degraded, unscheduled.Status);
        Assert.Contains($"No CRON schedule named \"{JobNames.Of<UnscheduledJob>()}\"", unscheduled.Description);
        Assert.Contains(legacyName, unscheduled.Description);
    }

    /// <summary>The check of a job type's schedule finds the schedule job conventions named.</summary>
    [Fact]
    public async Task AddFoundatioCronJob_WithJobConventions_ChecksTheScheduleTheyNamed()
    {
        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(Log);
        services.AddSingleton(typeof(ILogger<>), typeof(Logger<>));
        services.AddFoundatioJobs(j => j
            .UseStore(_store)
            .UseJobConventions(c => c.Name = type => type == typeof(UnscheduledJob) ? "conventions.unscheduled" : null)
            .Configure(o => { o.TimeProvider = _time; o.ShutdownTimeout = TimeSpan.Zero; })
            .AddCronJob<UnscheduledJob>("*/5 * * * * *"));
        services.AddHealthChecks().AddFoundatioCronJob<UnscheduledJob>(TimeSpan.FromSeconds(15));
        var provider = services.BuildServiceProvider();
        _providers.Add(provider);
        foreach (var service in provider.GetServices<IHostedService>())
        {
            await service.StartAsync(TestCancellationToken);
            _hostedServices.Add(service);
        }

        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (await _store.CountAsync(JobState.Succeeded, "conventions.unscheduled", TestCancellationToken) < 1)
        {
            Assert.True(DateTime.UtcNow < deadline, "The job did not succeed in time.");
            await Task.Delay(10, TestCancellationToken);
        }

        var report = await provider.GetRequiredService<HealthCheckService>().CheckHealthAsync(TestCancellationToken);
        Assert.Equal(HealthStatus.Healthy, report.Entries["foundatio-cron-conventions.unscheduled"].Status);
    }

    /// <summary>
    /// API13-3: a job with arguments is named after its arguments type, so the handler class passed to <c>AddJob</c>
    /// names the job, and the schedule, of the arguments it handles.
    /// </summary>
    [Fact]
    public async Task AddFoundatioCronJob_OfAHandlerOfArguments_ChecksTheScheduleOfItsArguments()
    {
        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(Log);
        services.AddSingleton(typeof(ILogger<>), typeof(Logger<>));
        services.AddFoundatioJobs(j => j
            .UseStore(_store)
            .Configure(o => { o.TimeProvider = _time; o.ShutdownTimeout = TimeSpan.Zero; })
            .AddJob<GenerateReportJob>()
            .AddCronJob("*/5 * * * * *", new GenerateReport("pdf")));
        services.AddHealthChecks().AddFoundatioCronJob<GenerateReportJob>(TimeSpan.FromSeconds(15), name: Check);
        var provider = services.BuildServiceProvider();
        _providers.Add(provider);
        foreach (var service in provider.GetServices<IHostedService>())
        {
            await service.StartAsync(TestCancellationToken);
            _hostedServices.Add(service);
        }

        Assert.Equal(JobNames.Of<GenerateReport>(), JobNames.Of<GenerateReportJob>());
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (await _store.CountAsync(JobState.Succeeded, JobNames.Of<GenerateReport>(), TestCancellationToken) < 1)
        {
            Assert.True(DateTime.UtcNow < deadline, "The report job did not succeed in time.");
            await Task.Delay(10, TestCancellationToken);
        }

        Assert.Equal(HealthStatus.Healthy, (await CheckAsync(provider)).Status);
        var ex = Assert.Throws<ArgumentException>(() => JobNames.Of<ReportsJob>());
        Assert.Contains("GenerateReport", ex.Message);
        Assert.Contains("SendReport", ex.Message);
        Assert.Equal(JobNames.Of<SelfNamedJob>(), JobNaming.GetName(typeof(SelfNamedJob)));
    }

    /// <summary>
    /// RT13-4: a window not longer than the time between two occurrences reports the schedule overdue while it waits for
    /// the next one, every time: an hourly schedule checked over 30 minutes or an hour, a weekday schedule over a day, or
    /// a daily schedule over 24 hours where daylight saving time makes one day 25 hours long.
    /// </summary>
    [Theory]
    [InlineData("0 0 * * * *", null, 30 * 60, "01:00:00")]
    [InlineData("0 0 * * * *", null, 60 * 60, "01:00:00")]
    [InlineData("0 0 9 * * MON-FRI", 7 * 24 * 60 * 60, 25 * 60 * 60, "3.00:00:00")]
    [InlineData("0 30 2 * * *", null, 24 * 60 * 60, "1.01:00:00", "America/Chicago")]
    public async Task AddFoundatioCronJob_WithAWindowNotLongerThanTheLongestGapBetweenOccurrences_FailsHostStart(string cron, int? retainSeconds, int windowSeconds, string gap, string? zone = null)
    {
        var options = new CronJobOptions
        {
            RetainSucceededFor = retainSeconds is { } retain ? TimeSpan.FromSeconds(retain) : null,
            TimeZone = zone is null ? null : TimeZoneInfo.FindSystemTimeZoneById(OperatingSystem.IsWindows() ? "Central Standard Time" : zone)
        };
        using var host = BuildHost(cron, options, TimeSpan.FromSeconds(windowSeconds));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => host.StartAsync(TestCancellationToken));

        Assert.Contains($"\"{Check}\" health check", ex.Message);
        Assert.Contains($"CRON schedule \"{Schedule}\" goes {gap} between its occurrences", ex.Message);
        Assert.Contains("Make succeededWithin longer", ex.Message);
    }

    /// <summary>
    /// RT13-5: the retention no longer limits the window, since the newest success is kept until a newer one could have
    /// replaced it: a daily schedule with the default retention and a 25 hour window, the guide's example, starts.
    /// </summary>
    [Theory]
    [InlineData("0 0 1 * * *", null, 25 * 60 * 60)]
    [InlineData("0 0 */2 * * *", 0, 3 * 60 * 60)]
    [InlineData("*/5 * * * * *", 0, 15)]
    [InlineData("0 0 * * * *", 0, 65 * 60)]
    [InlineData("0 0 9 * * MON-FRI", 0, 73 * 60 * 60)]
    public async Task AddFoundatioCronJob_WithAWindowLongerThanTheLongestGapBetweenOccurrences_StartsTheHost(string cron, int? retainSeconds, int windowSeconds)
    {
        var options = new CronJobOptions { RetainSucceededFor = retainSeconds is { } retain ? TimeSpan.FromSeconds(retain) : null };
        using var host = BuildHost(cron, options, TimeSpan.FromSeconds(windowSeconds));

        await host.StartAsync(TestCancellationToken);
        await host.StopAsync(TestCancellationToken);
    }

    [Fact]
    public async Task AddFoundatioCronJob_ForAScheduleThisProcessDoesNotRegister_FailsHostStart()
    {
        using var host = BuildHost("*/5 * * * * *", null, TimeSpan.FromSeconds(15), scheduleName: "tests.nope");

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => host.StartAsync(TestCancellationToken));

        Assert.Contains("No CRON schedule named \"tests.nope\"", ex.Message);
        Assert.Contains(Schedule, ex.Message);
    }

    [Fact]
    public void AddFoundatioCronJob_WithAnInvalidWindow_Throws()
    {
        var builder = new ServiceCollection().AddHealthChecks();

        Assert.Throws<ArgumentOutOfRangeException>(() => builder.AddFoundatioCronJob(Schedule, TimeSpan.Zero));
        Assert.Throws<ArgumentException>(() => builder.AddFoundatioCronJob(" ", TimeSpan.FromMinutes(1)));
    }

    public override async ValueTask DisposeAsync()
    {
        CountEventsJob.Gate?.TrySetResult();
        CountEventsJob.Gate = null;
        await StopAsync();
        await base.DisposeAsync();
    }

    private async Task StopAsync()
    {
        foreach (var service in Enumerable.Reverse(_hostedServices))
            await service.StopAsync(CancellationToken.None);
        _hostedServices.Clear();
        foreach (var provider in _providers)
            await provider.DisposeAsync();
        _providers.Clear();
    }

    private async Task<ServiceProvider> StartAsync(bool runsSchedule, HealthStatus? failureStatus = null, string scheduleName = Schedule,
        string cron = "*/5 * * * * *", TimeSpan? succeededWithin = null, CronJobOptions? cronOptions = null, IJobStore? store = null,
        Func<IServiceProvider, JobRegistrationInfo, bool>? runJobsWhere = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(Log);
        services.AddSingleton(typeof(ILogger<>), typeof(Logger<>));
        services.AddFoundatioJobs(j =>
        {
            j.UseStore(store ?? _store)
                .Configure(o => { o.TimeProvider = _time; o.ShutdownTimeout = TimeSpan.Zero; })
                .AddCronJob<CountEventsJob>(cron, cronOptions ?? new CronJobOptions { RetainSucceededFor = TimeSpan.Zero });
            if (runJobsWhere is not null)
                j.RunJobsWhere(runJobsWhere);
        });
        services.AddHealthChecks().AddFoundatioCronJob(scheduleName, succeededWithin ?? TimeSpan.FromSeconds(15), name: Check, failureStatus: failureStatus);

        var provider = services.BuildServiceProvider();
        _providers.Add(provider);
        provider.GetRequiredService<JobsStatus>();
        if (runsSchedule)
        {
            foreach (var service in provider.GetServices<IHostedService>())
            {
                await service.StartAsync(TestCancellationToken);
                _hostedServices.Add(service);
            }
        }

        return provider;
    }

    private IHost BuildHost(string cron, CronJobOptions? cronOptions, TimeSpan succeededWithin, string scheduleName = Schedule)
    {
        var builder = Host.CreateEmptyApplicationBuilder(null);
        builder.Services.AddSingleton<ILoggerFactory>(Log);
        builder.Services.AddSingleton(typeof(ILogger<>), typeof(Logger<>));
        builder.Services.AddFoundatioJobs(j => j
            .UseStore(_store)
            .Configure(o => { o.TimeProvider = _time; o.ShutdownTimeout = TimeSpan.Zero; })
            .AddCronJob<CountEventsJob>(cron, cronOptions ?? new CronJobOptions()));
        builder.Services.AddHealthChecks().AddFoundatioCronJob(scheduleName, succeededWithin, name: Check);
        return builder.Build();
    }

    private async Task<HealthReportEntry> CheckAsync(IServiceProvider provider)
    {
        var report = await provider.GetRequiredService<HealthCheckService>().CheckHealthAsync(r => r.Name == Check, TestCancellationToken);
        return report.Entries[Check];
    }

    private const string NoOccurrenceCreated = "the job store has no job for any occurrence in that time, so none was created: check that a running process schedules it (and that RunJobsWhere doesn't leave it out)";

    private static string FormatWindow(TimeSpan window) => window.ToString("c", System.Globalization.CultureInfo.InvariantCulture);

    private async Task WaitForSucceededAsync(int count)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (await _store.CountAsync(JobState.Succeeded, Schedule, TestCancellationToken) < count)
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException($"Occurrence {count} did not succeed in time.");

            await Task.Delay(10, TestCancellationToken);
        }
    }

    private async Task WaitForOccurrenceAsync(DateTimeOffset occurrence, JobState state)
    {
        string id = $"cron:{Schedule}:{occurrence.UtcDateTime:yyyyMMdd'T'HHmmss'Z'}";
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while ((await _store.GetAsync(id, TestCancellationToken))?.State != state)
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException($"{id} did not reach {state}; it is {(await _store.GetAsync(id, TestCancellationToken))?.State.ToString() ?? "missing"}.");

            await Task.Delay(10, TestCancellationToken);
        }
    }

    private sealed class CountingJobStore(IJobStore inner) : JobStoreDecorator(inner)
    {
        private int _gets;
        private int _queries;

        public int Gets => Volatile.Read(ref _gets);
        public int Queries => Volatile.Read(ref _queries);

        public void Reset()
        {
            Interlocked.Exchange(ref _gets, 0);
            Interlocked.Exchange(ref _queries, 0);
        }

        public override Task<JobInfo?> GetAsync(string jobId, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _gets);
            return base.GetAsync(jobId, cancellationToken);
        }

        public override Task<JobPage<JobInfo>> QueryAsync(JobQuery query, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _queries);
            return base.QueryAsync(query, cancellationToken);
        }
    }

    [Job(Name = Schedule)]
    public sealed class CountEventsJob : IJobHandler
    {
        public static volatile TaskCompletionSource? Gate;

        public Task HandleAsync(IJobContext context, CancellationToken cancellationToken) => Gate?.Task.WaitAsync(cancellationToken) ?? Task.CompletedTask;
    }

    public sealed class LegacyCountJob : IJob
    {
        public Task<JobResult> RunAsync(CancellationToken cancellationToken = default) => Task.FromResult(JobResult.Success);
    }

    public sealed record GenerateReport(string Format);

    public sealed record SendReport(string To);

    public sealed class GenerateReportJob : IJobHandler<GenerateReport>
    {
        public Task HandleAsync(GenerateReport arguments, IJobContext context, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    public sealed class ReportsJob : IJobHandler<GenerateReport>, IJobHandler<SendReport>
    {
        public Task HandleAsync(GenerateReport arguments, IJobContext context, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task HandleAsync(SendReport arguments, IJobContext context, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    /// <summary>Both a job without arguments, named after itself, and a handler of arguments.</summary>
    public sealed class SelfNamedJob : IJobHandler, IJobHandler<SendReport>
    {
        public Task HandleAsync(IJobContext context, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task HandleAsync(SendReport arguments, IJobContext context, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    public sealed class UnscheduledJob : IJobHandler
    {
        public Task HandleAsync(IJobContext context, CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
