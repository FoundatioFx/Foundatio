using System;

namespace Foundatio.Jobs;

/// <summary>
/// A registered job or CRON schedule, as <see cref="FoundatioJobsBuilder.RunJobsWhere"/> sees it. A schedule carries
/// the job it enqueues, so a predicate written about <see cref="JobType"/> decides a job and its schedules alike.
/// </summary>
public sealed class JobRegistrationInfo
{
    internal JobRegistrationInfo(string jobName, Type? jobType, Type? argumentsType, string? scheduleName)
    {
        JobName = jobName;
        JobType = jobType;
        ArgumentsType = argumentsType;
        ScheduleName = scheduleName;
    }

    /// <summary>The job name: the job's, or for a schedule, the job's it enqueues.</summary>
    public string JobName { get; }

    /// <summary>
    /// The job class, <c>TJob</c> for a legacy job run as <c>LegacyJob&lt;TJob&gt;</c>. For a schedule, the class of the
    /// job it enqueues, or null for a schedule of arguments whose job this process doesn't register.
    /// </summary>
    public Type? JobType { get; }

    /// <summary>The arguments the job takes, or a schedule enqueues it with; null for a job without arguments.</summary>
    public Type? ArgumentsType { get; }

    /// <summary>The CRON schedule's name when this is a schedule; null for a job.</summary>
    public string? ScheduleName { get; }

    /// <inheritdoc />
    public override string ToString() => ScheduleName is { } schedule ? $"schedule {schedule} ({JobName})" : $"job {JobName}";
}
