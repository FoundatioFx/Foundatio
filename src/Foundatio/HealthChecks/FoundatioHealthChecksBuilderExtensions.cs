using System;
using System.Collections.Generic;
using System.Linq;
using Foundatio.HealthChecks;
using Foundatio.Jobs;
using Foundatio.Messaging;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Adds health checks for Foundatio messaging and jobs.</summary>
public static class FoundatioHealthChecksBuilderExtensions
{
    private static readonly TimeSpan DefaultUnhealthyAfter = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Reports this process's message handlers, with one data entry per source they receive from. Healthy while starting
    /// (waiting for startup actions) and running; Degraded while receive or dead-letter errors are retried, with the last
    /// error in the description; <paramref name="failureStatus"/> when a processor stopped unexpectedly, startup failed,
    /// or errors have continued for <paramref name="unhealthyAfter"/>. Degraded, never worse, from a send or publish that
    /// throws until the next that succeeds, so a process that only sends reports a broker it can't reach (see
    /// <see cref="MessagingStatus.GetSendStatus"/>). The host fails to start if messaging is not configured.
    /// </summary>
    /// <remarks>
    /// Long-running errors are usually a broker outage, which restarting the process does not fix. Use the check for
    /// readiness, or pass <c>failureStatus: HealthStatus.Degraded</c> if a liveness probe uses it.
    /// </remarks>
    /// <param name="builder">The health checks builder.</param>
    /// <param name="name">The health check name.</param>
    /// <param name="failureStatus">Reported instead of <see cref="HealthStatus.Unhealthy"/>. Defaults to Unhealthy.</param>
    /// <param name="tags">Tags to filter by, for example "ready".</param>
    /// <param name="unhealthyAfter">How long errors may be retried before the check fails. Defaults to 5 minutes.</param>
    /// <example>
    /// <code>
    /// builder.Services.AddHealthChecks()
    ///     .AddFoundatioMessaging(tags: ["ready"])
    ///     .AddFoundatioJobs(tags: ["ready"]);
    /// </code>
    /// </example>
    public static IHealthChecksBuilder AddFoundatioMessaging(this IHealthChecksBuilder builder, string name = "foundatio-messaging",
        HealthStatus? failureStatus = null, IEnumerable<string>? tags = null, TimeSpan? unhealthyAfter = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var threshold = ValidateThreshold(unhealthyAfter);
        AddRequirement(builder, new HealthCheckRequirement(name, typeof(MessagingStatus), "AddFoundatioMessaging"));
        return builder.Add(new HealthCheckRegistration(name, sp => new MessagingHealthCheck(sp, threshold), failureStatus, tags));
    }

    /// <summary>
    /// Reports this process's job worker, with running jobs per job name, and its CRON scheduler. Healthy while starting
    /// and running; Degraded while claim or scheduling errors are retried, with the last error in the description;
    /// <paramref name="failureStatus"/> when the worker stopped unexpectedly, startup failed, or errors have continued
    /// for <paramref name="unhealthyAfter"/>. A job that throws is the job's failure, not the worker's, and does not
    /// affect health. Degraded, never worse, from an enqueue that throws until the next that succeeds, so a process that
    /// only enqueues reports a store it can't reach (see <see cref="JobsStatus.GetEnqueueStatus"/>). The host fails to
    /// start if jobs are not configured.
    /// </summary>
    /// <remarks>
    /// Long-running errors are usually a job store outage, which restarting the process does not fix. Use the check for
    /// readiness, or pass <c>failureStatus: HealthStatus.Degraded</c> if a liveness probe uses it.
    /// </remarks>
    /// <param name="builder">The health checks builder.</param>
    /// <param name="name">The health check name.</param>
    /// <param name="failureStatus">Reported instead of <see cref="HealthStatus.Unhealthy"/>. Defaults to Unhealthy.</param>
    /// <param name="tags">Tags to filter by, for example "ready".</param>
    /// <param name="unhealthyAfter">How long errors may be retried before the check fails. Defaults to 5 minutes.</param>
    public static IHealthChecksBuilder AddFoundatioJobs(this IHealthChecksBuilder builder, string name = "foundatio-jobs",
        HealthStatus? failureStatus = null, IEnumerable<string>? tags = null, TimeSpan? unhealthyAfter = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var threshold = ValidateThreshold(unhealthyAfter);
        AddRequirement(builder, new HealthCheckRequirement(name, typeof(JobsStatus), "AddFoundatioJobs"));
        return builder.Add(new HealthCheckRegistration(name, sp => new JobsHealthCheck(sp, threshold), failureStatus, tags));
    }

    /// <summary>
    /// Reports whether the CRON schedule <paramref name="scheduleName"/> has succeeded recently: Healthy when one of its
    /// occurrences scheduled in the last <paramref name="succeededWithin"/> has succeeded, on whichever instance ran it,
    /// or when the schedule is new, and <paramref name="failureStatus"/> when it is overdue (see
    /// <see cref="JobsStatus.GetScheduleHealthAsync"/>). It reads the job store, so every instance reports the same, and
    /// costs one or two reads by id per check while the schedule succeeds. The host fails to start if jobs are not
    /// configured, if this process doesn't register the schedule, or if the schedule's succeeded jobs may be gone before
    /// <paramref name="succeededWithin"/> ends.
    /// </summary>
    /// <remarks>
    /// Use it for monitoring and alerting, not for readiness or liveness probes: every instance reports the same, so one
    /// overdue schedule would take every instance out of rotation, or restart them all, and neither fixes a failing job.
    /// It reports <see cref="HealthStatus.Degraded"/> unless <paramref name="failureStatus"/> says otherwise, and tag it
    /// so a probe's endpoint leaves it out.
    /// Make <paramref name="succeededWithin"/> longer than the longest time between occurrences plus the job's longest
    /// run, for example 15 seconds for a schedule every 5 seconds. A new schedule, such as an hourly one on a fresh job
    /// store, is Healthy until it has been known for <paramref name="succeededWithin"/> or one of its jobs fails.
    /// </remarks>
    /// <param name="builder">The health checks builder.</param>
    /// <param name="scheduleName">
    /// The schedule: <see cref="CronJobOptions.Name"/>, which defaults to the job name. Use
    /// <see cref="AddFoundatioCronJob{TJob}"/> for a schedule with the default name.
    /// </param>
    /// <param name="succeededWithin">How recent an occurrence that succeeded must be.</param>
    /// <param name="name">The health check name. Defaults to <c>foundatio-cron-</c> followed by the schedule name.</param>
    /// <param name="failureStatus">Reported when the schedule is overdue. Defaults to <see cref="HealthStatus.Degraded"/>.</param>
    /// <param name="tags">Tags to filter by, for example "jobs" for a monitoring endpoint.</param>
    /// <example>
    /// <code>
    /// builder.Services.AddHealthChecks()
    ///     .AddFoundatioCronJob("stack-event-count", TimeSpan.FromSeconds(15), tags: ["jobs"]);
    /// </code>
    /// </example>
    public static IHealthChecksBuilder AddFoundatioCronJob(this IHealthChecksBuilder builder, string scheduleName, TimeSpan succeededWithin, string? name = null,
        HealthStatus? failureStatus = null, IEnumerable<string>? tags = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(scheduleName);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(succeededWithin, TimeSpan.Zero);
        if (name is not null)
            ArgumentException.ThrowIfNullOrWhiteSpace(name);

        name ??= $"foundatio-cron-{scheduleName}";
        AddRequirement(builder, new HealthCheckRequirement(name, typeof(JobsStatus), "AddFoundatioJobs",
            sp => sp.GetRequiredService<JobsStatus>().ValidateHealthCheck(scheduleName, succeededWithin)));
        return builder.Add(new HealthCheckRegistration(name, sp => new CronJobHealthCheck(sp, scheduleName, succeededWithin), failureStatus ?? HealthStatus.Degraded, tags));
    }

    /// <summary>
    /// Reports whether the CRON schedule of <typeparamref name="TJob"/> has succeeded recently, as
    /// <see cref="AddFoundatioCronJob(IHealthChecksBuilder, string, TimeSpan, string?, HealthStatus?, IEnumerable{string}?)"/>
    /// does for the schedule named <see cref="JobNames.Of{TJob}"/>, or as <see cref="FoundatioJobsBuilder.UseJobConventions"/>
    /// names it when <c>AddFoundatioJobs</c> was called first: the one <c>AddCronJob&lt;TJob&gt;</c> registers without
    /// a <see cref="CronJobOptions.Name"/>. A legacy job's schedule can be given as <c>TJob</c> or <c>LegacyJob&lt;TJob&gt;</c>,
    /// and a schedule of job arguments (<c>AddCronJob(cronExpression, arguments)</c>) as their type or the
    /// <see cref="IJobHandler{TArgs}"/> class that handles them.
    /// </summary>
    /// <param name="builder">The health checks builder.</param>
    /// <param name="succeededWithin">How recent an occurrence that succeeded must be.</param>
    /// <param name="name">The health check name. Defaults to <c>foundatio-cron-</c> followed by the schedule name.</param>
    /// <param name="failureStatus">Reported when the schedule is overdue. Defaults to <see cref="HealthStatus.Degraded"/>.</param>
    /// <param name="tags">Tags to filter by, for example "jobs" for a monitoring endpoint.</param>
    /// <example>
    /// <code>
    /// builder.Services.AddHealthChecks()
    ///     .AddFoundatioCronJob&lt;StackEventCountJob&gt;(TimeSpan.FromSeconds(30), tags: ["jobs"]);
    /// </code>
    /// </example>
    public static IHealthChecksBuilder AddFoundatioCronJob<TJob>(this IHealthChecksBuilder builder, TimeSpan succeededWithin, string? name = null,
        HealthStatus? failureStatus = null, IEnumerable<string>? tags = null) where TJob : class
    {
        ArgumentNullException.ThrowIfNull(builder);
        var conventions = (builder.Services.FirstOrDefault(d => d.ServiceType == typeof(JobsRegistrations))?.ImplementationInstance as JobsRegistrations)?.Conventions;
        return builder.AddFoundatioCronJob(JobNames.Of(typeof(TJob), conventions), succeededWithin, name, failureStatus, tags);
    }

    private static void AddRequirement(IHealthChecksBuilder builder, HealthCheckRequirement requirement)
    {
        builder.Services.AddSingleton(requirement);
        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, HealthCheckRequirementsValidator>());
    }

    private static TimeSpan ValidateThreshold(TimeSpan? unhealthyAfter)
    {
        var threshold = unhealthyAfter ?? DefaultUnhealthyAfter;
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(threshold, TimeSpan.Zero, nameof(unhealthyAfter));
        return threshold;
    }
}
