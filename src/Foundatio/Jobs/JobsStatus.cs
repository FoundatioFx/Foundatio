using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Foundatio.Jobs.Store;
using Foundatio.Utility;

namespace Foundatio.Jobs;

/// <summary>
/// What this process's job worker and CRON scheduler are doing, and how its CRON schedules are faring across every
/// instance. Registered by <c>AddFoundatioJobs</c>; Foundatio.Extensions.Hosting turns it into health checks.
/// </summary>
public sealed class JobsStatus
{
    private const string StartupFailed = "Startup failed; jobs will not run";
    private const int PageSize = 100;
    private const int MaxRead = 1000;
    private const int MaxOccurrencesToRead = 16;

    private readonly JobsRuntime _runtime;

    internal JobsStatus(JobsRuntime runtime)
    {
        _runtime = runtime;
    }

    /// <summary>
    /// The <c>worker</c> when job types are registered, and the <c>scheduler</c> when CRON jobs are. Empty when this
    /// process only enqueues. Both are <see cref="ProcessingState.Starting"/> until the startup gate opens.
    /// </summary>
    public IReadOnlyList<ProcessingStatus> GetComponents()
    {
        var result = new List<ProcessingStatus>(2);
        var hostState = _runtime.HostState;

        if (_runtime.Jobs.Count > 0)
        {
            var idle = _runtime.Jobs.Keys.ToDictionary(name => name, _ => 0, StringComparer.Ordinal);
            result.Add(_runtime.Worker?.GetStatus() ?? NotStarted("worker", hostState) with { ActiveByName = idle });
        }

        if (_runtime.Schedules.Count > 0 && _runtime.RunSchedules)
            result.Add(_runtime.Scheduler?.GetStatus() ?? NotStarted("scheduler", hostState));

        return result;
    }

    /// <summary>
    /// <c>enqueues</c>, while this process's enqueues through <see cref="IJobClient"/> are failing: from the first
    /// that throws until the next that succeeds, with its <see cref="ProcessingStatus.FailingSince"/> and
    /// <see cref="ProcessingStatus.LastError"/>. Null while they succeed, or before any. It lets a process that only
    /// enqueues, which has no worker, report a store it can't reach; the health check reports it as Degraded.
    /// </summary>
    public ProcessingStatus? GetEnqueueStatus() => _runtime.Enqueues.GetStatus();

    /// <summary>
    /// Every CRON schedule registered in this process, ordered by name, with when it is next due and whether this
    /// process schedules it: one that <see cref="FoundatioJobsBuilder.RunJobsWhere"/> left out is listed too, so a
    /// process that runs no schedules, such as a web app's admin page, can show them all. Read nothing from the job
    /// store; call <see cref="GetScheduleHealthAsync"/> for how a schedule is faring.
    /// </summary>
    public IReadOnlyList<CronScheduleInfo> GetSchedules()
    {
        var now = _runtime.TimeProvider.GetUtcNow();
        return _runtime.Registrations.Schedules.Values
            .OrderBy(s => s.Name, StringComparer.Ordinal)
            .Select(s => new CronScheduleInfo
            {
                Name = s.Name,
                JobName = s.JobName,
                CronExpression = s.ExpressionText,
                TimeZone = s.TimeZone,
                NextDue = s.GetNextOccurrence(now),
                RunsHere = _runtime.RunSchedules && _runtime.Schedules.ContainsKey(s.Name)
            })
            .ToList();
    }

    /// <summary>
    /// How the CRON schedule <paramref name="scheduleName"/> is faring across every instance: the newest of its
    /// occurrences scheduled in the last <paramref name="succeededWithin"/> that has succeeded, whichever instance ran
    /// it, when its next occurrence is due, and whether it is new or overdue. Read from the job store, so every instance
    /// gives the same answer, including a process that registers the schedule but doesn't run it (see
    /// <see cref="FoundatioJobsBuilder.RunJobsWhere"/>). Foundatio.Extensions.Hosting's CRON health check reports it.
    /// </summary>
    /// <remarks>
    /// Make <paramref name="succeededWithin"/> longer than the time between occurrences plus the job's longest run. The
    /// occurrences' jobs are read by id, newest first: one or two reads while the schedule succeeds, and at most the
    /// newest 16 occurrences in the window. A schedule's jobs are kept, even with a <see cref="CronJobOptions.RetainSucceededFor"/>
    /// of zero, until the occurrence after next is due, so the newest success stays visible until a newer one could have
    /// replaced it. While this process is new and no occurrence in the window has succeeded, it also reads the newest
    /// 1,000 jobs of the schedule's job name at most, in pages of 100, to tell whether the store knew the schedule
    /// before: an instance that starts after all of the schedule's jobs have expired treats the schedule as new until it
    /// has run for <paramref name="succeededWithin"/>.
    /// </remarks>
    /// <exception cref="ArgumentException">No CRON schedule of that name is registered in this process.</exception>
    public async Task<CronScheduleHealth> GetScheduleHealthAsync(string scheduleName, TimeSpan succeededWithin, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scheduleName);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(succeededWithin, TimeSpan.Zero);
        var schedule = GetSchedule(scheduleName);
        var now = _runtime.TimeProvider.GetUtcNow();
        var since = now - succeededWithin;

        JobInfo? succeeded = null, latest = null;
        bool failed = false;
        var occurrence = schedule.GetLatestOccurrence(since, now);
        for (int read = 0; occurrence is { } due && due >= since && read < MaxOccurrencesToRead; read++)
        {
            var job = await _runtime.Store.GetAsync(schedule.GetJobId(due), cancellationToken).AnyContext();
            latest ??= job;
            if (job?.State is JobState.Succeeded)
            {
                succeeded = job;
                break;
            }

            failed |= job?.State is JobState.Failed or JobState.Cancelled;
            occurrence = schedule.GetPreviousOccurrence(due);
        }

        var lastSucceeded = succeeded is null ? null : new JobDetails(succeeded, _runtime.Serializer);
        return new CronScheduleHealth
        {
            ScheduleName = schedule.Name,
            SucceededWithin = succeededWithin,
            LastSucceeded = lastSucceeded,
            LatestOccurrence = latest is null ? null : ReferenceEquals(latest, succeeded) ? lastSucceeded : new JobDetails(latest, _runtime.Serializer),
            NextDue = schedule.GetNextOccurrence(now),
            IsNew = succeeded is null && !failed && await IsNewAsync(schedule, since, cancellationToken).AnyContext()
        };
    }

    /// <summary>
    /// Throws when <see cref="GetScheduleHealthAsync"/> can't report on the CRON schedule <paramref name="scheduleName"/>
    /// over <paramref name="succeededWithin"/>: the schedule isn't registered in this process, or it can go longer than
    /// the window between two occurrences (checked over the next year, daylight saving included), so it would
    /// be reported overdue while it waits for its next occurrence. Foundatio.Extensions.Hosting calls it when the host starts.
    /// </summary>
    /// <exception cref="ArgumentException">No CRON schedule of that name is registered in this process.</exception>
    /// <exception cref="InvalidOperationException">The window is not longer than the schedule's longest gap between occurrences.</exception>
    public void ValidateHealthCheck(string scheduleName, TimeSpan succeededWithin)
    {
        var schedule = GetSchedule(scheduleName);
        if (schedule.GetLongestGap(_runtime.TimeProvider.GetUtcNow()) is not { } gap || gap.Length < succeededWithin)
            return;

        throw new InvalidOperationException($"CRON schedule \"{schedule.Name}\" goes {Format(gap.Length)} between its occurrences at "
            + $"{gap.Start.ToString("O", CultureInfo.InvariantCulture)} and {(gap.Start + gap.Length).ToString("O", CultureInfo.InvariantCulture)}, "
            + $"and its health check looks back {Format(succeededWithin)}, so it would report the schedule overdue while it waits for an occurrence. "
            + "Make succeededWithin longer than that plus the job's longest run.");

        static string Format(TimeSpan value) => value.ToString("c", CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Whether the schedule is new: this process set up its jobs less than the window ago, and the store keeps none of
    /// its jobs scheduled before the window, nor a failed or cancelled one.
    /// </summary>
    private async Task<bool> IsNewAsync(CronSchedule schedule, DateTimeOffset since, CancellationToken cancellationToken)
    {
        if (_runtime.CreatedAt <= since)
            return false;

        var query = new JobQuery { Name = schedule.JobName, Limit = PageSize };
        for (int read = 0; read < MaxRead; read += PageSize)
        {
            var page = await _runtime.Store.QueryAsync(query, cancellationToken).AnyContext();
            foreach (var job in page.Jobs)
            {
                if (job.ScheduleName == schedule.Name && (job.ScheduledFor < since || job.State is JobState.Failed or JobState.Cancelled))
                    return false;
            }

            if (page.ContinuationToken is null)
                return true;

            query = query with { ContinuationToken = page.ContinuationToken };
        }

        return true;
    }

    private CronSchedule GetSchedule(string scheduleName)
    {
        if (_runtime.Registrations.Schedules.TryGetValue(scheduleName, out var schedule))
            return schedule;

        throw new ArgumentException($"No CRON schedule named \"{scheduleName}\" is registered in this process. "
            + $"Registered: {(_runtime.Registrations.Schedules.Count > 0 ? String.Join(", ", _runtime.Registrations.Schedules.Keys) : "none")}.", nameof(scheduleName));
    }

    private static ProcessingStatus NotStarted(string name, ProcessingState hostState) => new()
    {
        Name = name,
        State = hostState == ProcessingState.Running ? ProcessingState.Starting : hostState,
        LastError = hostState == ProcessingState.Faulted ? StartupFailed : null
    };
}
