using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Foundatio.Jobs;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Foundatio.HealthChecks;

/// <summary>Reports whether a CRON schedule has succeeded recently, or is still new, on any instance, from the job store.</summary>
internal sealed class CronJobHealthCheck : IHealthCheck
{
    private readonly IServiceProvider _services;
    private readonly string _scheduleName;
    private readonly TimeSpan _succeededWithin;

    public CronJobHealthCheck(IServiceProvider services, string scheduleName, TimeSpan succeededWithin)
    {
        _services = services;
        _scheduleName = scheduleName;
        _succeededWithin = succeededWithin;
    }

    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        if (_services.GetService<JobsStatus>() is not { } status)
            return new HealthCheckResult(context.Registration.FailureStatus, "Jobs are not configured: call AddFoundatioJobs.");

        CronScheduleHealth health;
        try
        {
            health = await status.GetScheduleHealthAsync(_scheduleName, _succeededWithin, cancellationToken).ConfigureAwait(false);
        }
        catch (ArgumentException ex)
        {
            return new HealthCheckResult(context.Registration.FailureStatus, ex.Message);
        }

        if (health.LastSucceeded is not { } job)
        {
            string window = TimeSpan.FromSeconds(Math.Floor(_succeededWithin.TotalSeconds)).ToString("c", CultureInfo.InvariantCulture);
            return health.IsOverdue
                ? new HealthCheckResult(context.Registration.FailureStatus, $"No occurrence of CRON schedule {_scheduleName} scheduled in the last {window} has succeeded; "
                    + DescribeLatest(health), data: GetLatestData(health))
                : HealthCheckResult.Healthy($"CRON schedule {_scheduleName} is new: no occurrence has had {window} to succeed yet");
        }

        var data = new Dictionary<string, object> { ["jobId"] = job.Id, ["scheduledFor"] = job.ScheduledFor, ["createdAt"] = job.CreatedAt };
        if (job.CompletedAt is { } completedAt)
            data["completedAt"] = completedAt;
        if (health.NextDue is { } nextDue)
            data["nextDue"] = nextDue;

        return HealthCheckResult.Healthy($"CRON schedule {_scheduleName} last succeeded with the occurrence scheduled for {job.ScheduledFor.ToString("O", CultureInfo.InvariantCulture)}", data);
    }

    /// <summary>Why an overdue schedule has no success: what happened to its newest occurrence in the window, or that it has none.</summary>
    private static string DescribeLatest(CronScheduleHealth health)
    {
        if (health.LatestOccurrence is not { } job)
            return "the job store has no job for any occurrence in that time, so none was created: check that a running process schedules it (and that RunJobsWhere doesn't leave it out)";

        string latest = $"the latest, {job.Id}, scheduled for {Format(job.ScheduledFor)},";
        return job.State switch
        {
            JobState.Failed => $"{latest} failed on attempt {job.Attempt}: {job.Error ?? "no error recorded"}",
            JobState.Cancelled => $"{latest} was cancelled{(job.Message is { } message ? $": {message}" : "")}",
            JobState.Running => $"{latest} has been running since {Format(job.StartedAt ?? job.UpdatedAt)} on {job.WorkerId ?? "an unknown worker"} (attempt {job.Attempt}"
                + (job.Progress is { } progress ? $", {progress}% done" : "") + ")",
            JobState.Queued when job.Attempt > 0 => $"{latest} is queued to retry at {Format(job.AvailableAt)} after attempt {job.Attempt} failed: {job.Error ?? "no error recorded"}",
            _ => $"{latest} is queued and has not started: check that a running process runs job {job.Name}"
        };
    }

    /// <summary>The newest occurrence's job in the window, for dashboards, and when the next one is due.</summary>
    private static Dictionary<string, object> GetLatestData(CronScheduleHealth health)
    {
        var data = new Dictionary<string, object>();
        if (health.LatestOccurrence is { } job)
        {
            data["latestJobId"] = job.Id;
            data["latestState"] = job.State.ToString();
            data["latestAttempt"] = job.Attempt;
            data["latestScheduledFor"] = job.ScheduledFor;
            if (job.StartedAt is { } startedAt)
                data["latestStartedAt"] = startedAt;
            if (job.WorkerId is { } workerId)
                data["latestWorkerId"] = workerId;
            if (job.Error is { } error)
                data["latestError"] = error;
        }

        if (health.NextDue is { } nextDue)
            data["nextDue"] = nextDue;
        return data;
    }

    private static string Format(DateTimeOffset time) => time.ToString("O", CultureInfo.InvariantCulture);
}
