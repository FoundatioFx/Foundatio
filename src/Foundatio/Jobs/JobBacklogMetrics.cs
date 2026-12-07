using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Foundatio.Utility;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Foundatio.Jobs;

/// <summary>
/// Counts the jobs of every name of <see cref="JobBacklogMetricsOptions"/> every interval while the host runs, for the
/// <c>foundatio.jobs.count</c> gauge, which reports the latest counts when it is observed instead of reading the store then.
/// </summary>
internal sealed class JobBacklogMetrics : BackgroundService
{
    // The longest one count may take before it is given up for this interval.
    private static readonly TimeSpan MaxCountTime = TimeSpan.FromSeconds(30);

    private static readonly (JobState State, string Name)[] CountedStates = [(JobState.Queued, "queued"), (JobState.Running, "running"), (JobState.Failed, "failed")];

    private static readonly ConcurrentDictionary<JobBacklogMetrics, byte> Running = new();

    internal static readonly ObservableGauge<long> Count = FoundatioDiagnostics.Meter.CreateObservableGauge("foundatio.jobs.count", Observe, "{job}",
        "Jobs of a name in the job store, by foundatio.job.state (queued, running, failed), as last counted");

    private readonly JobsRuntime _runtime;
    private readonly JobBacklogMetricsOptions _options;
    private readonly ILogger _logger;
    private volatile IReadOnlyList<Measurement<long>> _counted = [];

    public JobBacklogMetrics(JobsRuntime runtime, IOptions<JobBacklogMetricsOptions> options)
    {
        _runtime = runtime;
        _options = options.Value;
        _options.Validate();
        _logger = runtime.LoggerFactory.CreateLogger<JobBacklogMetrics>();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        var names = GetJobNames();
        _logger.LogDebug("Counting the jobs of {Count} job names every {Interval}", names.Count, _options.Interval);

        Running.TryAdd(this, 0);
        try
        {
            using var timer = new PeriodicTimer(_options.Interval, _runtime.TimeProvider);
            do
            {
                _counted = await CountAsync(names, stoppingToken).AnyContext();
            } while (await timer.WaitForNextTickAsync(stoppingToken).AnyContext());
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        finally
        {
            Running.TryRemove(this, out _);
        }
    }

    /// <summary>
    /// The names of the jobs this process runs and of those its CRON schedules enqueue; of the jobs and schedules
    /// RunJobsWhere leaves out where <see cref="JobBacklogMetricsOptions.CountLeftOut"/> says so; and those the options
    /// add, each once, in order.
    /// </summary>
    internal List<string> GetJobNames()
    {
        bool countLeftOut = _options.CountLeftOut ?? _runtime.Jobs.Count == 0;
        IEnumerable<string> jobs = countLeftOut ? _runtime.Registrations.Jobs.Keys : _runtime.Jobs.Keys;
        IEnumerable<CronSchedule> schedules = countLeftOut ? _runtime.Registrations.Schedules.Values : _runtime.Schedules.Values;
        return jobs
            .Concat(schedules.Select(s => s.JobName))
            .Concat(_options.JobNames)
            .Concat(_options.JobTypes.Select(type => JobNames.Of(type, _runtime.Registrations.Conventions)))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();
    }

    private async Task<IReadOnlyList<Measurement<long>>> CountAsync(List<string> names, CancellationToken stoppingToken)
    {
        var timeout = _options.Interval < MaxCountTime ? _options.Interval : MaxCountTime;
        var counted = await Task.WhenAll(names.Select(async name =>
        {
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            cancellation.CancelAfter(timeout);
            try
            {
                var measurements = new Measurement<long>[CountedStates.Length];
                for (int i = 0; i < CountedStates.Length; i++)
                {
                    long count = await _runtime.Store.CountAsync(CountedStates[i].State, name, cancellation.Token).AnyContext();
                    measurements[i] = new Measurement<long>(count, new TagList { { JobsInstruments.JobName, name }, { JobsInstruments.JobState, CountedStates[i].Name } });
                }

                return measurements;
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Could not count the jobs named {JobName} for the backlog metrics; it reports none until the next count", name);
                return [];
            }
        })).AnyContext();

        return counted.SelectMany(m => m).ToList();
    }

    private static IEnumerable<Measurement<long>> Observe()
    {
        foreach (var metrics in Running.Keys)
        {
            foreach (var measurement in metrics._counted)
                yield return measurement;
        }
    }
}
