using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Foundatio.Jobs;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Foundatio.Extensions.Hosting.HealthChecks;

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
                ? new HealthCheckResult(context.Registration.FailureStatus, $"No occurrence of CRON schedule {_scheduleName} scheduled in the last {window} has succeeded")
                : HealthCheckResult.Healthy($"CRON schedule {_scheduleName} is new: no occurrence has had {window} to succeed yet");
        }

        var data = new Dictionary<string, object> { ["jobId"] = job.Id, ["scheduledFor"] = job.ScheduledFor, ["createdAt"] = job.CreatedAt };
        if (job.CompletedAt is { } completedAt)
            data["completedAt"] = completedAt;
        if (health.NextDue is { } nextDue)
            data["nextDue"] = nextDue;

        return HealthCheckResult.Healthy($"CRON schedule {_scheduleName} last succeeded with the occurrence scheduled for {job.ScheduledFor.ToString("O", CultureInfo.InvariantCulture)}", data);
    }
}
