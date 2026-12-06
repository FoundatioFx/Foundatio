using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Metrics;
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

public class JobBacklogMetricsTests : TestWithLoggingBase
{
    private readonly InMemoryJobStore _store = new();
    private readonly Probe _probe = new();
    private readonly List<IHostedService> _hosted = [];
    private ServiceProvider? _provider;

    public JobBacklogMetricsTests(ITestOutputHelper output) : base(output)
    {
    }

    [Fact]
    public async Task AddBacklogMetrics_CountsEveryKnownJobNameAndTheNamesItAdds()
    {
        // Arrange
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _probe.Gate = gate.Task;
        await StartAsync(j => j
            .AddJob<MetricsBlockingJob>(new JobTypeOptions { MaxConcurrency = 1 })
            .AddJob<MetricsFailingJob>(new JobTypeOptions { RetryPolicy = RetryPolicy.None })
            .AddJob<MetricsLeftOutJob>()
            .AddCronJob("0 0 1 1 *", new MetricsScheduled(), new CronJobOptions { Name = "metrics.schedule" })
            .RunJobsWhere((_, job) => job.JobType != typeof(MetricsLeftOutJob))
            .AddBacklogMetrics(b =>
            {
                b.Interval = TimeSpan.FromMilliseconds(50);
                b.CountLeftOut = true;
                b.AddJob("metrics.enqueued-only").AddJob<MetricsEnqueuedOnly>();
            }));

        // Act
        var jobs = _provider!.GetRequiredService<IJobClient>();
        for (int i = 0; i < 3; i++)
            await jobs.EnqueueAsync<MetricsBlockingJob>(cancellationToken: TestCancellationToken);
        await jobs.EnqueueAsync<MetricsFailingJob>(cancellationToken: TestCancellationToken);
        await jobs.EnqueueAsync<MetricsLeftOutJob>(cancellationToken: TestCancellationToken);
        await jobs.EnqueueByNameAsync("metrics.enqueued-only", cancellationToken: TestCancellationToken);
        await jobs.EnqueueAsync(new MetricsEnqueuedOnly(), cancellationToken: TestCancellationToken);

        // Assert
        var observed = await ObserveUntilAsync(o => o.Count("metrics.blocking", "running") == 1 && o.Count("metrics.blocking", "queued") == 2 && o.Count("metrics.failing", "failed") == 1
            && o.Count("metrics.left-out", "queued") == 1 && o.Count("metrics.enqueued-only", "queued") == 1 && o.Count("metrics.enqueued-only-args", "queued") == 1);
        Assert.Equal(0, observed.Count("metrics.failing", "queued"));
        Assert.Equal(["failed", "queued", "running"], observed.Measured.Where(m => m.JobName == "metrics.scheduled").Select(m => m.State).Order());
        Assert.All(observed.Measured.Where(m => m.JobName == "metrics.scheduled"), m => Assert.Equal(0, m.Value));
        gate.SetResult();
    }

    /// <summary>
    /// The jobs RunJobsWhere leaves out are counted, by default, only in a process that runs none of the registered
    /// jobs, such as the web app, so the workers that each run a group don't all count every job name.
    /// </summary>
    [Theory]
    [InlineData(null, true, true)]
    [InlineData(null, false, false)]
    [InlineData(true, false, true)]
    [InlineData(false, true, false)]
    public async Task AddBacklogMetrics_WithJobsRunJobsWhereLeavesOut_CountsThemWhereCountLeftOutSays(bool? countLeftOut, bool runsNone, bool countsLeftOut)
    {
        await StartAsync(j => j
            .AddJob<MetricsStoppedJob>()
            .AddJob<MetricsLeftOutJob>()
            .RunJobsWhere((_, job) => !runsNone && job.JobType != typeof(MetricsLeftOutJob))
            .AddBacklogMetrics(b =>
            {
                b.Interval = TimeSpan.FromMilliseconds(50);
                b.CountLeftOut = countLeftOut;
                b.AddJob("metrics.enqueued-only");
            }));

        var observed = await ObserveUntilAsync(o => o.Measured.Any(m => m.JobName == "metrics.enqueued-only"));

        Assert.Equal(countsLeftOut, observed.Measured.Any(m => m.JobName == "metrics.left-out"));
        Assert.Equal(!runsNone || countsLeftOut, observed.Measured.Any(m => m.JobName == "metrics.stopped"));
    }

    [Fact]
    public async Task AddBacklogMetrics_WithJobConventions_CountsTheJobsItAddsByTheirConventionalNames()
    {
        await StartAsync(j => j
            .UseJobConventions(c => c.Name = type => type == typeof(MetricsUnnamed) ? "metrics.conventional" : null)
            .AddBacklogMetrics(b =>
            {
                b.Interval = TimeSpan.FromMilliseconds(50);
                b.AddJob<MetricsUnnamed>();
            }));

        await _provider!.GetRequiredService<IJobClient>().EnqueueAsync(new MetricsUnnamed(), cancellationToken: TestCancellationToken);

        await ObserveUntilAsync(o => o.Count("metrics.conventional", "queued") == 1);
    }

    [Fact]
    public async Task AddBacklogMetrics_AfterTheHostStops_ReportsNothing()
    {
        await StartAsync(j => j.AddJob<MetricsStoppedJob>().AddBacklogMetrics(b => b.Interval = TimeSpan.FromMilliseconds(50)));
        await ObserveUntilAsync(o => o.Measured.Any(m => m.JobName == "metrics.stopped"));

        await StopAsync();

        Assert.DoesNotContain(Observe().Measured, m => m.JobName == "metrics.stopped");
    }

    [Fact]
    public Task AddBacklogMetrics_WithAnIntervalOfZero_FailsToStart()
    {
        return Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => StartAsync(j => j.AddJob<MetricsStoppedJob>().AddBacklogMetrics(b => b.Interval = TimeSpan.Zero)));
    }

    public override async ValueTask DisposeAsync()
    {
        await StopAsync();
        await base.DisposeAsync();
    }

    private async Task StartAsync(Action<FoundatioJobsBuilder> configure)
    {
        var collection = new ServiceCollection();
        collection.AddSingleton<ILoggerFactory>(Log);
        collection.AddSingleton(typeof(ILogger<>), typeof(Logger<>));
        collection.AddSingleton(_probe);
        collection.AddFoundatioJobs(j =>
        {
            j.UseStore(_store).Configure(o => o.ShutdownTimeout = TimeSpan.Zero);
            configure(j);
        });

        _provider = collection.BuildServiceProvider();
        foreach (var service in _provider.GetServices<IHostedService>())
        {
            await service.StartAsync(TestCancellationToken);
            _hosted.Add(service);
        }
    }

    private async Task StopAsync()
    {
        _probe.Gate = Task.CompletedTask;
        foreach (var service in Enumerable.Reverse(_hosted))
            await service.StopAsync(CancellationToken.None);
        _hosted.Clear();

        if (_provider is not null)
            await _provider.DisposeAsync();
        _provider = null;
    }

    private async Task<Observed> ObserveUntilAsync(Func<Observed, bool> condition)
    {
        var deadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 10;
        while (true)
        {
            var observed = Observe();
            if (condition(observed))
                return observed;

            Assert.True(Stopwatch.GetTimestamp() < deadline, $"The job gauge did not report the expected counts in time: {String.Join(", ", observed.Measured.Select(m => $"{m.JobName} {m.State}={m.Value}"))}.");
            await Task.Delay(25, TestCancellationToken);
        }
    }

    /// <summary>Observes the job count gauge once.</summary>
    private static Observed Observe()
    {
        var measured = new List<Measured>();
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, l) =>
            {
                if (instrument.Meter.Name == FoundatioDiagnostics.Meter.Name && instrument.Name == "foundatio.jobs.count")
                    l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
        {
            string? name = null, state = null;
            foreach (var tag in tags)
            {
                if (tag.Key == "foundatio.job.name")
                    name = tag.Value?.ToString();
                else if (tag.Key == "foundatio.job.state")
                    state = tag.Value?.ToString();
            }

            measured.Add(new Measured(name!, state!, value));
        });
        listener.Start();
        listener.RecordObservableInstruments();
        return new Observed(measured);
    }

    private sealed record Measured(string JobName, string State, long Value);

    private sealed record Observed(List<Measured> Measured)
    {
        public long Count(string jobName, string state) => Measured.Where(m => m.JobName == jobName && m.State == state).Sum(m => m.Value);
    }

    public sealed class Probe
    {
        public Task Gate { get; set; } = Task.CompletedTask;
    }

    [Job(Name = "metrics.blocking")]
    public sealed class MetricsBlockingJob(Probe probe) : IJobHandler
    {
        public Task HandleAsync(IJobContext context, CancellationToken cancellationToken) => probe.Gate.WaitAsync(cancellationToken);
    }

    [Job(Name = "metrics.failing")]
    public sealed class MetricsFailingJob : IJobHandler
    {
        public Task HandleAsync(IJobContext context, CancellationToken cancellationToken) => throw new InvalidOperationException("fails");
    }

    [Job(Name = "metrics.left-out")]
    public sealed class MetricsLeftOutJob : IJobHandler
    {
        public Task HandleAsync(IJobContext context, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    [Job(Name = "metrics.stopped")]
    public sealed class MetricsStoppedJob : IJobHandler
    {
        public Task HandleAsync(IJobContext context, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    [Job(Name = "metrics.scheduled")]
    public sealed record MetricsScheduled;

    public sealed record MetricsUnnamed;

    [Job(Name = "metrics.enqueued-only-args")]
    public sealed record MetricsEnqueuedOnly;
}
